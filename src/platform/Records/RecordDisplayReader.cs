using System.Runtime.Versioning;
using NexusPipeline.Core.Records;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Records;

public sealed record RecordAttemptDisplay(Guid AttemptId, DateTimeOffset? StartedAt,
    DateTimeOffset? EndedAt, long? DurationMilliseconds);
public sealed record RecordDisplay(Guid RunId, string TargetName, string? UserName, string? Mode,
    long MaximumAttempts, DateTimeOffset? StartedAt, IReadOnlyList<RecordAttemptDisplay> Attempts)
{
    public IReadOnlyList<RecordAccountDisplay> Accounts { get; init; } = [];
    public IReadOnlyList<RecordStepDisplay> Steps { get; init; } = [];
    public IReadOnlyList<RunDiagnostic> Diagnostics { get; init; } = [];
}
public sealed record RecordStepDisplay(string StepId, string ScriptName);
public sealed record RecordAccountDisplay(Guid UserId, string Name, IReadOnlyList<string> StepIds);

[SupportedOSPlatform("windows")]
public sealed class RecordDisplayReader(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
{
    public RecordDisplay? Read(Guid runId)
    {
        if (runId == Guid.Empty) throw new ArgumentException("record_run_invalid");
        return RunSummaryArchive.ReadIndexed(instance, runId) is { HistoryRetiredAt: null } summary ? summary.Display : null;
    }

    internal RecordDisplay Capture(CompletedRunRecord record)
    {
        var runId = record.FinalAttempt.RunId;
        var receipts = new AttemptHistoryReader(database, null).ReadPage(new(runId, Limit: 100, AfterOrdinal: 0)).Items;
        if (receipts.Count == 0) throw new IOException("record_display_source_unbound");
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var first = receipts[0];
        var journal = OperationRecoveryStore.ReadInside(connection, transaction, first.JournalId);
        var metadata = AttemptPreparedBinding.ReadPlanMetadata(instance, contracts, journal);
        var total = metadata.Total;
        if (metadata.Plan.RunId != runId.ToString("D") || metadata.Plan.AttemptId != first.Facts.AttemptId.ToString("D") ||
            metadata.Plan.AttemptOrdinal != first.Facts.Ordinal || journal.PlanDigest != first.PlanDigest)
            throw new IOException("record_display_source_unbound");
        var reference = total.DefinitionBundle;
        if (reference.SizeBytes is < 1 or > StrictJson.MaximumBytes) throw new IOException("record_display_source_unbound");
        using var stream = new RuntimePayloadStore(instance, contracts).OpenVerified(new(reference.RelativePath,
            reference.SizeBytes, reference.Sha256));
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        var bundle = ExecutionPlanCodec.ReadDefinitions(bytes);
        var target = total.QueueId is null
            ? bundle.Scripts.SingleOrDefault(item => item.Id == record.AutomationId.ToString("D"))?.Name
            : total.QueueId == record.AutomationId.ToString("D")
                ? bundle.Queues.SingleOrDefault(item => item.Id == total.QueueId)?.Name : null;
        if (target is null) throw new IOException("record_display_source_unbound");
        var user = record.UserId is { } userId
            ? bundle.Users.SingleOrDefault(item => item.Id == userId.ToString("D"))?.Name : null;
        if (record.UserId.HasValue && user is null) throw new IOException("record_display_source_unbound");
        var observations = new List<RunBudgetObservation>();
        var budget = RunBudgetRows.Read(connection, transaction, runId, observations.Add);
        var timings = new List<RecordAttemptDisplay>();
        long? previousConsumed = 0;
        foreach (var receipt in receipts)
        {
            var saved = observations.Where(item => item.JournalId == receipt.JournalId).ToArray();
            var terminal = saved.SingleOrDefault(item => item.TerminalReceiptDigest == receipt.SourceReceiptDigest);
            var start = receipt.Facts.Ordinal == 1 ? budget?.FirstPreparedAtUtc
                : saved.FirstOrDefault(item => item.TerminalReceiptDigest is null)?.ObservedAtUtc;
            var duration = terminal is { ClockRegressed: false } && previousConsumed.HasValue
                ? terminal.ConsumedMilliseconds - previousConsumed : null;
            if (duration < 0) throw new IOException("record_display_timing_unbound");
            timings.Add(new(receipt.Facts.AttemptId, start, terminal?.ObservedAtUtc, duration));
            previousConsumed = terminal?.ConsumedMilliseconds;
        }
        return new(runId, target, user, budget is null ? null : budget.OccurrenceId.HasValue ? "auto" : "manual",
            total.RetryPolicy.MaximumAttempts, budget?.FirstPreparedAtUtc, timings.AsReadOnly())
        {
            Diagnostics = new RunDiagnosticStore(instance, database).Read(receipts.Select(item => item.JournalId)),
            Steps = total.Selection.Select(item => new RecordStepDisplay(item.StepId,
                bundle.Scripts.Single(script => script.Id == item.ScriptId).Name)).ToArray(),
            Accounts = total.Selection.GroupBy(item => item.UserId).Select(group => new RecordAccountDisplay(
                Guid.Parse(group.Key), bundle.Users.Single(item => item.Id == group.Key).Name,
                group.Select(item => item.StepId).ToArray())).ToArray()
        };
    }
}
