using System.Runtime.Versioning;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Records;

public sealed record ContentRetirementPage(Guid OperationId, Guid CleanupJournalId, string LastSha256, int Count);

[SupportedOSPlatform("windows")]
public sealed class RunRetentionService
{
    private readonly RuntimeInstance _instance;
    internal RuntimeInstance Instance => _instance;
    private readonly NexusStateDatabase _database;
    private readonly ContractReader _contracts;
    private readonly InstanceLease _lease;
    private readonly ResourceLeaseManager _resources;
    private readonly RecoveryIndex _index;
    private static readonly ResourceClaim[] Claims = [
        new("records:retention", ResourceClaimMode.Mutation), new("runtime:payloads", ResourceClaimMode.Reference),
        new("notifications:queue", ResourceClaimMode.Mutation)];

    public RunRetentionService(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        InstanceLease lease, ResourceLeaseManager resources, RecoveryIndex index)
    {
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot ||
            !StringComparer.OrdinalIgnoreCase.Equals(database.DatabasePath, DatabaseLayout.RuntimePath(instance)) ||
            !resources.UsesRecoveryIndex(index)) throw RecordRetirementCodec.Invalid();
        _instance = instance; _database = database; _contracts = contracts; _lease = lease; _resources = resources; _index = index;
    }

    public ContentRetirementPage? RetireLogsPage(Guid operationId, string subjectId, Guid runId,
        string afterSha256, int limit)
        => Retire(operationId, runId, afterSha256, limit, RetirementContentKind.Logs);

    public ContentRetirementPage? RetireImagesPage(Guid operationId, string subjectId, Guid runId,
        string afterSha256, int limit)
        => Retire(operationId, runId, afterSha256, limit, RetirementContentKind.Images);

    private ContentRetirementPage? Retire(Guid operationId, Guid runId, string after, int limit, RetirementContentKind kind)
    {
        if (runId == Guid.Empty || after != "" && !FileTreePolicy.Digest(after) || limit is < 1 or > 128)
            throw new ArgumentException("record_retirement_query_invalid");
        _lease.VerifyHeld(_instance);
        using var root = _resources.TryAcquire(operationId, Claims).Lease ?? throw new IOException("record_retirement_admission_blocked");
        _lease.PublishExecution(() =>
        {
            RequireRecovery(_index.Current);
            var reader = new RetirementFamilyReader(_instance, _database, _contracts);
            var family = reader.CaptureMetadata(runId);
            reader.VerifyForPublication(family);
            var summary = RunSummaryArchive.ReadIndexed(_instance, runId) ?? throw new IOException("record_retirement_run_pending");
            using (var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true))
            using (var transaction = DatabaseConnections.BeginRead(connection))
            {
                RecordRetirementRows.RequireSettledInside(connection, transaction, runId, family.Attempts.Length);
                foreach (var attempt in family.Attempts) RecordRetirementRows.RequireWritersInside(connection, transaction, attempt);
                transaction.Commit();
            }
            RunMediaRetention.Retire(_instance, summary, kind);
        });
        return null;
    }

    internal bool RetireEmptyHistory(Guid runId, long settingsRevision, DateTimeOffset now)
    {
        _lease.VerifyHeld(_instance);
        var claims = Claims.Append(new ResourceClaim("settings:host", ResourceClaimMode.Reference)).ToArray();
        using var root = _resources.TryAcquire(Guid.NewGuid(), claims).Lease ?? throw new IOException("record_retirement_admission_blocked");
        return _lease.PublishExecution(() =>
        {
            RequireRecovery(_index.Current);
            var reader = new RetirementFamilyReader(_instance, _database, _contracts);
            var family = reader.CaptureMetadata(runId); reader.VerifyForPublication(family);
            var summary = RunSummaryArchive.ReadIndexed(_instance, runId) ?? throw new IOException("record_retirement_run_pending");
            if (!summary.RetiredMedia.Contains(RetirementContentKind.Logs) ||
                !summary.RetiredMedia.Contains(RetirementContentKind.Images)) return false;
            return _database.Write((connection, transaction) =>
            {
                var settings = HostSettingsRows.ReadCurrent(connection, transaction);
                if (settings.Revision != settingsRevision) throw new IOException("record_retirement_settings_changed");
                RecordRetirementRows.RequireSettledInside(connection, transaction, runId, family.Attempts.Length);
                using var command = RecordRetirementRows.Command(connection, transaction,
                    "SELECT o.created_at FROM main.execution_start_sources s JOIN main.operations o USING(operation_id) WHERE s.run_id=$0 AND s.attempt_ordinal=1;", runId);
                var start = DateTimeOffset.ParseExact(command.ExecuteScalar() as string ?? throw RecordRetirementCodec.Invalid(), "O",
                    System.Globalization.CultureInfo.InvariantCulture);
                var cutoff = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local).Date.AddDays(1 - settings.Values.HistoryRetentionDays);
                if (TimeZoneInfo.ConvertTime(start, TimeZoneInfo.Local).Date >= cutoff) return false;
                command.CommandText = "UPDATE main.run_records SET history_retired_at_utc_ticks=$time WHERE run_id=$0 AND history_retired_at_utc_ticks IS NULL;";
                command.Parameters.AddWithValue("$time", now.UtcTicks);
                if (command.ExecuteNonQuery() != 1) return false;
                RunSummaryArchive.Publish(_instance, summary with { HistoryRetiredAt = now });
                return true;
            }, false);
        });
    }

    private static void RequireRecovery(RecoveryProjection projection)
    {
        if (!projection.IsReady || projection.GlobalBlockReason is not null || projection.Isolations.Count != 0 || projection.ResourceHolds.Count != 0)
            throw new IOException("record_retirement_recovery_pending");
    }
}
