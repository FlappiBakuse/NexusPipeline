using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Configuration;

internal static class ConfigurationRunHistory
{
    private static readonly HashSet<string> Reasons = ["configuration_sync_allowed", "configuration_sync_disabled", "configuration_sync_not_due",
        "configuration_sync_empty", "configuration_sync_shape_conflict", "configuration_sync_shrinking", "configuration_sync_invalid_content",
        "configuration_sync_capture_rejected", "configuration_sync_unchanged"];

    internal static void Verify(SqliteConnection connection, SqliteTransaction transaction, ConfigurationRunStatus session, string subject,
        IReadOnlyDictionary<ConfigurationAddress, FrozenRunState> sources, RuntimePayloadStore snapshots)
    {
        var (initial, final) = RunProgressStore.ReadReceipts(connection, transaction, session.SessionId);
        var executed = RunStopEvidence.HasExecutedWriter(connection, transaction, session);
        var initialCount = initial is null ? 0 : 1;
        var finalCount = final is null ? 0 : 1;
        if (initial is not null && (!initial.WasSampled || initial.ElapsedMilliseconds is < 15000 or > 922337203685477 ||
            session.ClosedElapsedMilliseconds < initial.ElapsedMilliseconds) || final?.OperationId != session.CompletionOperationId ||
            final is not null && (final.WasSampled != executed || final.ElapsedMilliseconds != session.ClosedElapsedMilliseconds) ||
            session.SyncOrdinal != initialCount + (final?.WasSampled == true ? 1 : 0) ||
            session.Revision != 1 + (session.EnteredRunning ? 1 : 0) + initialCount + finalCount ||
            !session.EnteredRunning && (session.Phase == ConfigurationRunPhase.Running || session.SyncOrdinal != 0) ||
            session.Phase == ConfigurationRunPhase.Prepared && (session.EnteredRunning || final is not null))
            throw new IOException("configuration_run_sync_cursor_unbound");
        var revisions = session.Resources.ToDictionary(item => item.Address, item => item.ExpectedRevision);
        if (initial is not null) VerifyOperation(connection, transaction, session, subject, initial, false, executed, revisions, sources, snapshots);
        if (final is not null) VerifyOperation(connection, transaction, session, subject, final, true, executed, revisions, sources, snapshots);
        if (session.Resources.Any(item => revisions[item.Address] != item.CurrentRevision)) throw new IOException("configuration_run_resource_cursor_unbound");
    }

    private static void VerifyOperation(SqliteConnection connection, SqliteTransaction transaction, ConfigurationRunStatus session, string subject,
        RunSyncReceipt receipt, bool finish, bool executed, IDictionary<ConfigurationAddress, long> revisions,
        IReadOnlyDictionary<ConfigurationAddress, FrozenRunState> sources, RuntimePayloadStore snapshots)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT subject_id,operation_kind,status,request_digest FROM main.operations WHERE operation_id=$operation;";
        command.Parameters.AddWithValue("$operation", receipt.OperationId.ToString("D"));
        using (var row = command.ExecuteReader())
            if (!row.Read() || row.GetString(0) != subject || row.GetString(1) != (finish ? "configuration.run.finish" : "configuration.run.sync") ||
                row.GetString(2) != "completed" || !FileTreePolicy.Digest(row.GetString(3))) throw new IOException("configuration_run_sync_operation_unbound");
        var items = receipt.Items;
        if (items.IsDefaultOrEmpty || !items.Select(item => item.Address).SequenceEqual(session.Resources.Select(item => item.Address)))
            throw new IOException("configuration_run_sync_membership_unbound");
        foreach (var item in items)
        {
            if (!Reasons.Contains(item.ReasonCode) || item.PreviousRevision != revisions[item.Address] ||
                item.CurrentRevision != item.PreviousRevision + (item.ReasonCode == "configuration_sync_allowed" ? 1 : 0) ||
                !(sources[item.Address].AutoSyncEnabled && (finish ? sources[item.Address].SyncAtFinish : sources[item.Address].SyncInitially)) !=
                    (item.ReasonCode == "configuration_sync_disabled") ||
                item.ReasonCode == "configuration_sync_not_due" && (!finish || executed) ||
                finish && !executed && item.ReasonCode is not ("configuration_sync_not_due" or "configuration_sync_disabled"))
                throw new IOException("configuration_run_sync_result_unbound");
            revisions[item.Address] = item.CurrentRevision;
            foreach (var revision in new[] { item.PreviousRevision, item.CurrentRevision }.Distinct())
            {
                var saved = ConfigurationRevisionRows.Read(connection, transaction, item.Address, revision, snapshots, null).Revision;
                var source = sources[item.Address].Source;
                if (saved.UserId != source.UserId || saved.ScriptId != source.ScriptId || saved.Contract != source.Contract)
                    throw new IOException("configuration_run_history_revision_unbound");
            }
        }
        var published = ConfigurationBatchReceipt.Find(connection, transaction, receipt.OperationId)?.Items ?? [];
        if (published.Any(item => !item.Changed) ||
            !published.Select(item => (item.Address, item.Revision)).SequenceEqual(items.Where(item => item.ReasonCode == "configuration_sync_allowed")
            .Select(item => (item.Address, item.CurrentRevision))))
            throw new IOException("configuration_run_sync_publication_unbound");
    }
}
