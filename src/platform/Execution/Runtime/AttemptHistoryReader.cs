using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Collections.Immutable;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;

namespace NexusPipeline.Platform.Execution;

public sealed class AttemptHistoryReader(NexusStateDatabase database, RuntimeInstance? archive) : IAttemptHistoryReader
{
    public AttemptHistoryPage ReadPage(AttemptHistoryQuery query)
    {
        AttemptHistoryPolicy.Validate(query);
        if (archive is { } instance && RunSummaryArchive.ReadIndexed(instance, query.RunId) is { } summary)
        {
            if (summary.HistoryRetiredAt is not null) return new([], null);
            var page = summary.Attempts.Where(item => item.Facts.Ordinal > query.AfterOrdinal).Take(query.Limit + 1)
                .Select(item => item.Receipt ?? throw new IOException("attempt_history_metadata_unrecognized")).ToArray();
            return page.Length > query.Limit ? new(page[..query.Limit], page[query.Limit - 1].Facts.Ordinal) : new(page, null);
        }
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        return ReadInside(connection, transaction, query);
    }

    internal static AttemptHistoryPage ReadInside(SqliteConnection connection, SqliteTransaction transaction, AttemptHistoryQuery query)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT attempt_id," + AttemptReceiptStore.ReceiptColumns + " FROM main.attempt_receipts WHERE run_id=$run AND ordinal>$ordinal " +
            "AND NOT EXISTS(SELECT 1 FROM main.run_records WHERE run_id=$run AND history_retired_at_utc_ticks IS NOT NULL) ORDER BY ordinal LIMIT $limit;";
        command.Parameters.AddWithValue("$run", query.RunId.ToString("D"));
        command.Parameters.AddWithValue("$ordinal", query.AfterOrdinal);
        command.Parameters.AddWithValue("$limit", query.Limit + 1);
        var rows = new List<(Guid AttemptId, AttemptReceiptStore.StoredReceipt Receipt)>();
        var previousOrdinal = query.AfterOrdinal;
        var hasNext = false;
        using (var reader = command.ExecuteReader())
            while (reader.Read())
            {
                var text = reader.GetString(0); var ordinal = reader.GetInt32(2);
                if (!Guid.TryParseExact(text, "D", out var id) || id == Guid.Empty || id.ToString("D") != text ||
                    ordinal is < 1 or > 99 || ordinal <= previousOrdinal)
                    throw new IOException("attempt_history_metadata_unrecognized");
                if (rows.Count == query.Limit) { hasNext = true; break; }
                rows.Add((id, AttemptReceiptStore.ReadColumns(reader, 1, ordinal)));
                previousOrdinal = ordinal;
            }
        // All keys, including the lookahead, are checked before binding the returned receipt bodies.
        var records = new List<AttemptReceipt>(rows.Count);
        foreach (var item in rows)
        {
            var receipt = item.Receipt.Bind(item.AttemptId);
            if (receipt.Facts.RunId != query.RunId)
                throw new IOException("attempt_history_metadata_unrecognized");
            records.Add(receipt);
        }
        return new(records.AsReadOnly(), hasNext ? records[^1].Facts.Ordinal : null);
    }
}

internal sealed class AttemptHistoryCursor
{
    private ImmutableArray<JournalDocument> _history = [];
    private EffectGateState? _gate;
    internal int Count => _history.Length;
    internal JournalDocument? Previous => _history.IsEmpty ? null : _history[^1];
    internal HashSet<FileLogBaselineReference> Baselines { get; } = [];
    internal HashSet<HookResultIntent> Hooks { get; } = [];
    internal HashSet<StepResultState> Results { get; } = [];
    internal HistoricalTargetEvidence Targets { get; }
    internal ImmutableDictionary<string, int>? PreviousInvocations { get; set; }

    internal AttemptHistoryCursor(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        ExecutionPlan total, string totalSha256)
    { Targets = new(instance, database, contracts, total, totalSha256); }

    private AttemptHistoryCursor(AttemptHistoryCursor previous)
    {
        _history = previous._history; _gate = previous._gate;
        Baselines.UnionWith(previous.Baselines); Hooks.UnionWith(previous.Hooks); Results.UnionWith(previous.Results);
        Targets = previous.Targets.Fork(); PreviousInvocations = previous.PreviousInvocations;
    }

    internal AttemptHistoryCursor? Fork(IReadOnlyList<JournalDocument> history, EffectGateState gate)
    {
        if (history.Count < Count || _gate is EffectGateState.Entered or EffectGateState.Sealed && gate != _gate) return null;
        for (var index = 0; index < Count; index++)
            if (!ReferenceEquals(_history[index], history[index])) return null;
        return new(this);
    }

    internal void Complete(IReadOnlyList<JournalDocument> history, EffectGateState gate)
    { _history = history.ToImmutableArray(); _gate = gate; }
}
