using System.Globalization;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Records;

public sealed record ContentRetirementPage(Guid OperationId, Guid CleanupJournalId, string LastSha256, int Count);

[SupportedOSPlatform("windows")]
public sealed class RunRetentionService(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
    InstanceLease lease, ResourceLeaseManager resources, RecoveryIndex index)
{
    internal RuntimeInstance Instance => instance;
    private static readonly ResourceClaim[] Claims = [
        new("records:retention", ResourceClaimMode.Mutation), new("notifications:queue", ResourceClaimMode.Mutation)];

    public ContentRetirementPage? RetireLogsPage(Guid operationId, string subjectId, Guid runId, string afterSha256, int limit) =>
        Retire(operationId, runId, afterSha256, limit, RetirementContentKind.Logs);

    public ContentRetirementPage? RetireImagesPage(Guid operationId, string subjectId, Guid runId, string afterSha256, int limit) =>
        Retire(operationId, runId, afterSha256, limit, RetirementContentKind.Images);

    private ContentRetirementPage? Retire(Guid operationId, Guid runId, string after, int limit, RetirementContentKind kind)
    {
        if (runId == Guid.Empty || after != "" && !FileTreePolicy.Digest(after) || limit is < 1 or > 128)
            throw new ArgumentException("record_retirement_query_invalid");
        lease.VerifyHeld(instance);
        using var root = resources.TryAcquire(operationId, Claims).Lease ?? throw new IOException("record_retirement_admission_blocked");
        lease.PublishExecution(() => RunMediaRetention.Retire(instance, ReadSettled(runId), kind));
        return null;
    }

    internal bool RetireEmptyHistory(Guid runId, long settingsRevision, DateTimeOffset now)
    {
        lease.VerifyHeld(instance);
        var claims = Claims.Append(new ResourceClaim("settings:host", ResourceClaimMode.Reference)).ToArray();
        using var root = resources.TryAcquire(Guid.NewGuid(), claims).Lease ?? throw new IOException("record_retirement_admission_blocked");
        return lease.PublishExecution(() =>
        {
            var summary = ReadSettled(runId);
            if (!summary.RetiredMedia.Contains(RetirementContentKind.Logs) ||
                !summary.RetiredMedia.Contains(RetirementContentKind.Images)) return false;
            return database.Write((connection, transaction) =>
            {
                var settings = HostSettingsRows.ReadCurrent(connection, transaction);
                if (settings.Revision != settingsRevision) throw new IOException("record_retirement_settings_changed");
                RequireSettledInside(connection, transaction, runId);
                using var command = DatabaseConnections.Command(connection, transaction,
                    "SELECT o.created_at FROM execution_start_sources s JOIN operations o USING(operation_id) WHERE s.run_id=$0 AND s.attempt_ordinal=1;", runId.ToString("D"));
                var start = DateTimeOffset.ParseExact(command.ExecuteScalar() as string ?? throw new IOException("record_retirement_run_pending"),
                    "O", CultureInfo.InvariantCulture);
                var cutoff = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local).Date.AddDays(1 - settings.Values.HistoryRetentionDays);
                if (TimeZoneInfo.ConvertTime(start, TimeZoneInfo.Local).Date >= cutoff) return false;
                if (DatabaseConnections.Execute(connection, transaction,
                    "UPDATE run_records SET history_retired_at_utc_ticks=$0 WHERE run_id=$1 AND history_retired_at_utc_ticks IS NULL;", now.UtcTicks, runId) != 1)
                    return false;
                RunSummaryArchive.Publish(instance, summary with { HistoryRetiredAt = now });
                return true;
            }, false);
        });
    }

    private RunSummary ReadSettled(Guid runId)
    {
        var projection = index.Current;
        if (!resources.UsesRecoveryIndex(index) || !projection.IsReady || projection.GlobalBlockReason is not null ||
            projection.Isolations.Count != 0 || projection.ResourceHolds.Count != 0)
            throw new IOException("record_retirement_recovery_pending");
        var summary = RunSummaryArchive.ReadIndexed(instance, runId) ?? throw new IOException("record_retirement_run_pending");
        using var connection = database.Open();
        var journals = new List<Guid>();
        using (var transaction = DatabaseConnections.BeginRead(connection))
        {
            RequireSettledInside(connection, transaction, runId);
            using (var command = DatabaseConnections.Command(connection, transaction,
                "SELECT journal_id FROM attempt_receipts WHERE run_id=$0 ORDER BY ordinal;", runId.ToString("D")))
            using (var rows = command.ExecuteReader())
                while (rows.Read()) journals.Add(Guid.Parse(rows.GetString(0)));
            transaction.Commit();
        }
        foreach (var journal in journals)
        {
            var state = AttemptWriterState.Read(instance, database, contracts, journal);
            AttemptTerminalEvidence.RequireStopped(database, journal);
            AttemptTerminalEvidence.RequireArtifacts(instance, database, contracts, state);
            using var transaction = DatabaseConnections.BeginRead(connection);
            AttemptTerminalEvidence.RequireRestoredInside(connection, transaction, state,
                allowUnregistered: state.Gate.State == EffectGateState.Sealed, requireCompletedGroups: true, stepId: null);
            transaction.Commit();
        }
        return summary;
    }

    private static void RequireSettledInside(SqliteConnection connection, SqliteTransaction transaction, Guid runId)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT NOT EXISTS(SELECT 1 FROM run_records WHERE run_id=$0)
                OR EXISTS(SELECT 1 FROM execution_start_sources s
                    LEFT JOIN attempt_receipts a ON a.operation_id=s.operation_id
                    LEFT JOIN operation_journals j ON j.journal_id=s.journal_id
                    WHERE s.run_id=$0 AND (a.attempt_id IS NULL OR j.phase IS NOT 'committed' OR a.recovery_outcome NOT IN (0,2)))
                OR EXISTS(SELECT 1 FROM execution_retry_intents i
                    LEFT JOIN execution_retry_outcomes o ON o.retry_operation_id=i.operation_id
                    WHERE i.run_id=$0 AND o.operation_id IS NULL
                    AND NOT EXISTS(SELECT 1 FROM attempt_receipts a WHERE a.operation_id=i.next_operation_id));
            """, runId.ToString("D"));
        if ((long)command.ExecuteScalar()! != 0) throw new IOException("record_retirement_run_pending");
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM notification_receipt_sources s JOIN notification_receipt_progress p USING(operation_id) WHERE s.run_id=$0 AND p.next_ordinal!=p.route_count) OR EXISTS(SELECT 1 FROM notification_receipt_sources s JOIN notification_deliveries d ON d.source_operation_id=s.operation_id WHERE s.run_id=$0 AND d.state IN ('Pending','Sending','Unknown'));";
        if ((long)command.ExecuteScalar()! != 0) throw new IOException("record_retirement_notification_pending");
    }
}
