using NexusPipeline.Platform.Composition;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Scheduling;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Scheduling;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class ScheduleOccurrenceStore(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
    ResourceLeaseManager resources, TimeProvider clock) : IScheduleOccurrenceStore
{
    private readonly object _waitingGate = new();
    private long _waitingRevision = -1;
    private int _waitingLimit;
    private ImmutableArray<ScheduledOccurrence> _waiting = [];
    private (SQLitePCL.sqlite3 Handle, long DataVersion, AutomationCatalog Catalog)? _catalogSnapshot;
    private IReadOnlyList<ScheduleDiagnostic> _diagnostics = [];
    internal IReadOnlyList<ScheduleDiagnostic> Diagnostics => Volatile.Read(ref _diagnostics);
    internal DateTimeOffset? NextDue(DateTimeOffset after) =>
        ScheduleMinutePolicy.NextOccurrence(new AutomationDefinitionStore(database).Read(), after);

    public ScheduleCheckpoint ReadCheckpoint()
    {
        RequireInstance();
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var watermark = ScheduleMinuteRows.Checkpoint(connection, transaction);
        var revision = database.AutomationConfig.ReadRevision(connection, transaction);
        return new(watermark, revision);
    }

    public ImmutableArray<ScheduledOccurrence> CommitMinute(ScheduleMinuteScan scan)
    {
        ArgumentNullException.ThrowIfNull(scan);
        return CommitMinuteCore(scan, retainEmpty: true);
    }

    public ImmutableArray<ScheduledOccurrence> CommitCurrentMinute() => CommitMinuteCore(null, retainEmpty: false);

    internal ScheduleMinuteDocument? CommitProviderMinute(long minute)
    {
        if (clock.GetUtcNow().ToUnixTimeSeconds() / 60 != minute) return null;
        _ = CommitMinuteCore(null, retainEmpty: true);
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        return ScheduleMinuteRows.ReadMinute(connection, transaction, ScheduleMinuteCodec.OperationId(instance.InstanceId, minute), instance.InstanceId);
    }

    private ImmutableArray<ScheduledOccurrence> CommitMinuteCore(ScheduleMinuteScan? scan, bool retainEmpty)
    {
        RequireInstance();
        var admission = resources.TryAcquire(Guid.NewGuid(),
            [new("scheduling:state", ResourceClaimMode.Mutation), new("automation:definitions", ResourceClaimMode.Reference),
                new("settings:host", ResourceClaimMode.Reference)]);
        using var root = admission.Lease ?? throw new ScheduleResourceUnavailable(admission);
        var committed = lease.PublishExecution(() =>
        {
            RequireInstance();
            var now = clock.GetUtcNow();
            if (now.Offset != TimeSpan.Zero || now < DateTimeOffset.UnixEpoch) throw new IOException("schedule_clock_invalid");
            var operationId = ScheduleMinuteCodec.OperationId(instance.InstanceId, now.ToUnixTimeSeconds() / 60);
            using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
            using (var transaction = DatabaseConnections.BeginRead(connection))
            {
                if (ScheduleMinuteRows.ReadMinuteOccurrences(connection, transaction, operationId, instance.InstanceId) is { } prior)
                    return prior;
            }
            AutomationCatalog catalog;
            ScheduleMinuteWatermark watermark;
            long catalogVersion, settingsRevision;
            using var catalogConnection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
            using (var transaction = DatabaseConnections.BeginRead(catalogConnection))
            {
                catalogVersion = ReadCatalogVersion(catalogConnection, transaction);
                catalog = ReadCatalog(catalogConnection, transaction, catalogVersion);
                watermark = ScheduleMinuteRows.Checkpoint(catalogConnection, transaction);
                settingsRevision = HostSettingsRows.ReadCurrent(catalogConnection, transaction).Revision;
            }
            var diagnostics = new List<ScheduleDiagnostic>();
            var expected = ScheduleMinutePolicy.Scan(instance.InstanceId, catalog, watermark, now, diagnostics.Add);
            Volatile.Write(ref _diagnostics, Array.AsReadOnly(diagnostics.ToArray()));
            if (scan is not null && !JsonElement.DeepEquals(JsonSerializer.SerializeToElement(scan, ScheduleMinuteCodec.Options),
                JsonSerializer.SerializeToElement(expected, ScheduleMinuteCodec.Options))) throw new IOException("schedule_scan_changed");
            if (watermark.HighestUtcMinute >= expected.HighestUtcMinute) return [];
            if (!retainEmpty && expected.Occurrences.IsEmpty) return [];
            var document = new ScheduleMinuteDocument(instance.InstanceId, now, settingsRevision, expected);
            return database.Write((connection, transaction) =>
            {
                if (ScheduleMinuteRows.ReadMinuteOccurrences(connection, transaction, operationId, instance.InstanceId) is { } replay)
                    return replay;
                var actual = ScheduleMinuteRows.Checkpoint(connection, transaction);
                if (actual != watermark || database.AutomationConfig.ReadRevision(connection, transaction) != catalog.Revision)
                    throw new IOException("schedule_source_revision_conflict");
                var settings = HostSettingsRows.ReadCurrent(connection, transaction);
                if (settings.Revision != settingsRevision)
                    throw new IOException("schedule_source_revision_conflict");
                HostSettingsRows.EnsureFrozen(connection, transaction, settings);
                using var command = connection.CreateCommand(); command.Transaction = transaction;
                var waiting = ScheduleWaitingCapacity.CountInside(connection, transaction);
                foreach (var candidate in document.Scan.Occurrences)
                {
                    command.CommandText = "SELECT 1 FROM main.schedule_state WHERE occurrence_id=$occurrence;";
                    command.Parameters.AddWithValue("$occurrence", candidate.OccurrenceId.ToString("D"));
                    if (command.ExecuteScalar() is null) waiting++;
                    command.Parameters.RemoveAt("$occurrence");
                }
                if (waiting > ScheduleWaitingCapacity.Maximum) throw new IOException("schedule_waiting_capacity");
                ScheduleMinuteRows.Insert(connection, transaction, document);
                return ScheduleMinuteRows.ReadMinuteOccurrences(connection, transaction, operationId, instance.InstanceId) ??
                    throw ScheduleMinuteCodec.Invalid();
            }, false);
        });
        if (!lease.IsSimulation) lease.PublishExecution(() => ScheduleQueuedActivities.RegisterWaiting(instance, database, lease, resources, root));
        return committed;
    }

    private long ReadCatalogVersion(SqliteConnection connection, SqliteTransaction? transaction) =>
        database.AutomationConfig.ReadRevision(connection, transaction);

    private AutomationCatalog ReadCatalog(SqliteConnection connection, SqliteTransaction transaction, long version)
    {
        var handle = connection.Handle!;
        // The read transaction pins the catalog, and SQLite versions are local to the native handle.
        if (_catalogSnapshot is { } saved && ReferenceEquals(saved.Handle, handle) && saved.DataVersion == version)
            return saved.Catalog;
        var catalog = database.AutomationConfig.Read(connection, transaction).Catalog;
        _catalogSnapshot = (handle, version, catalog);
        return catalog;
    }

    public ImmutableArray<ScheduledOccurrence> ReadWaiting(int limit)
    {
        if (limit is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(limit));
        RequireInstance();
        lock (_waitingGate)
        {
            var revision = database.DomainSequence(DatabaseDomain.Runtime);
            if (_waitingRevision == revision && _waitingLimit == limit) return _waiting;
            var waiting = ReadWaitingCore(limit);
            if (revision == database.DomainSequence(DatabaseDomain.Runtime))
            { _waiting = waiting; _waitingRevision = revision; _waitingLimit = limit; }
            return waiting;
        }
    }

    private ImmutableArray<ScheduledOccurrence> ReadWaitingCore(int limit)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, false, true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var ids = ScheduleWaitingCapacity.ReadPageInside(connection, transaction, limit);
        var waiting = ids.Select(id => ScheduleMinuteRows.ReadOccurrence(connection, transaction, id, instance.InstanceId)).ToImmutableArray();
        transaction.Commit();
        return waiting;
    }

    public ScheduledOccurrence BlockWaiting(ScheduledOccurrence expected, string reasonCode)
    {
        RequireInstance();
        if (reasonCode is not ("schedule_source_unavailable" or "schedule_source_cancelled" or "schedule_budget_continuity_unknown"))
            throw new ArgumentException("schedule_block_reason_invalid");
        if (expected.InstanceId != instance.InstanceId || expected.SubjectId != ScheduleMinuteCodec.Subject)
            throw ScheduleMinuteCodec.Invalid();
        using var origin = PreparedExecutionOrigin.Capture(instance, database, lease, expected.Frozen.OccurrenceId, allowBlocked: true, revalidate: false);
        using var root = origin.AcquireMetadata(resources);
        return lease.PublishExecution(() =>
        {
            var saved = database.Write((connection, transaction) =>
        {
            var actual = ScheduleMinuteRows.ReadOccurrence(connection, transaction, expected.Frozen.OccurrenceId, instance.InstanceId);
            if (actual.Frozen != expected.Frozen || actual.SubjectId != expected.SubjectId ||
                actual.InstanceId != expected.InstanceId) throw new IOException("schedule_occurrence_changed");
            if (actual.Phase is ScheduleOccurrencePhase.Accepted or ScheduleOccurrencePhase.Completed) return actual;
            ScheduleMinuteRows.Block(connection, transaction, actual.Frozen.OccurrenceId, reasonCode);
            return ScheduleMinuteRows.ReadOccurrence(connection, transaction, actual.Frozen.OccurrenceId, instance.InstanceId);
        }, false);
            if (saved.Phase == ScheduleOccurrencePhase.Blocked)
            { lease.RunBudgets.Release(saved.Frozen.RunId); origin.ReleaseBlocked(resources); }
            return saved;
        });
    }

    private void RequireInstance()
    {
        lease.VerifyHeld(instance);
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot)
            throw new IOException("schedule_instance_unbound");
    }

}

internal static class ScheduleMinuteRows
{
    internal static ScheduleMinuteWatermark Checkpoint(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT revision,utc_minute FROM schedule_state WHERE revision IS NOT NULL ORDER BY revision DESC LIMIT 1;");
        using var row = command.ExecuteReader();
        return row.Read() ? new(row.GetInt64(0), row.GetInt64(1)) : new(0, null);
    }

    internal static ScheduleMinuteDocument? ReadMinute(SqliteConnection connection, SqliteTransaction transaction, Guid id, Guid instance)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT document_json FROM schedule_state WHERE occurrence_id=$0 AND revision IS NOT NULL;", id.ToString("D"));
        if (command.ExecuteScalar() is not string json) return null;
        var saved = JsonSerializer.Deserialize<ScheduleMinuteDocument>(json, ScheduleMinuteCodec.Options) ?? throw ScheduleMinuteCodec.Invalid();
        if (saved.InstanceId != instance || id != ScheduleMinuteCodec.OperationId(instance, saved.Scan.HighestUtcMinute))
            throw ScheduleMinuteCodec.Invalid();
        return saved;
    }

    internal static ImmutableArray<ScheduledOccurrence>? ReadMinuteOccurrences(SqliteConnection connection,
        SqliteTransaction transaction, Guid id, Guid instance)
    {
        var minute = ReadMinute(connection, transaction, id, instance);
        return minute?.Scan.Occurrences.Select(item => ReadOccurrence(connection, transaction, item.OccurrenceId, instance)).ToImmutableArray();
    }

    internal static ScheduledOccurrence ReadOccurrence(SqliteConnection connection, SqliteTransaction transaction, Guid id, Guid instance)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT c.document_json,c.run_id,c.start_operation_id,c.reason_code,o.status,o.subject_id,o.operation_kind,o.initial_journal_id
            FROM schedule_state c LEFT JOIN operations o ON o.operation_id=c.start_operation_id
            WHERE c.occurrence_id=$0 AND c.minute_id IS NOT NULL;
            """, id.ToString("D"));
        using var row = command.ExecuteReader();
        if (!row.Read()) throw ScheduleMinuteCodec.Invalid();
        var proposal = JsonSerializer.Deserialize<ScheduledOccurrenceProposal>(row.GetString(0), ScheduleMinuteCodec.Options)
            ?? throw ScheduleMinuteCodec.Invalid();
        if (proposal.OccurrenceId != id || row.GetString(1) != proposal.RunId.ToString("D") ||
            row.GetString(2) != proposal.StartOperationId.ToString("D"))
            throw ScheduleMinuteCodec.Invalid();
        var reason = row.IsDBNull(3) ? null : row.GetString(3);
        var phase = reason is null ? ScheduleOccurrencePhase.WaitingForAdmission : ScheduleOccurrencePhase.Blocked;
        Guid? journal = null;
        if (!row.IsDBNull(4))
        {
            if (reason is not null || row.GetString(5) != ScheduleMinuteCodec.Subject || row.GetString(6) != "execution.start" || row.IsDBNull(7))
                throw ScheduleMinuteCodec.Invalid();
            phase = row.GetString(4) == "accepted" ? ScheduleOccurrencePhase.Accepted : ScheduleOccurrencePhase.Completed;
            journal = Guid.Parse(row.GetString(7));
        }
        return new(instance, proposal, ScheduleMinuteCodec.Subject, phase, journal, null, reason);
    }

    internal static void Insert(SqliteConnection connection, SqliteTransaction transaction, ScheduleMinuteDocument minute)
    {
        var scan = minute.Scan;
        var id = ScheduleMinuteCodec.OperationId(minute.InstanceId, scan.HighestUtcMinute);
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO schedule_state(occurrence_id,utc_minute,revision,settings_revision,document_json)
            VALUES($0,$1,$2,$3,$4);
            """, id, scan.HighestUtcMinute, scan.ExpectedWatermarkRevision + 1, minute.SettingsRevision,
            Serialize(minute));
        foreach (var item in scan.Occurrences)
            DatabaseConnections.Execute(connection, transaction, """
                INSERT INTO schedule_state(occurrence_id,minute_id,utc_minute,settings_revision,document_json,run_id,start_operation_id,waiting)
                VALUES($0,$1,$2,$3,$4,$5,$6,1) ON CONFLICT(occurrence_id) DO NOTHING;
                """, item.OccurrenceId, id, scan.HighestUtcMinute, minute.SettingsRevision, Serialize(item), item.RunId, item.StartOperationId);
    }

    internal static void Block(SqliteConnection connection, SqliteTransaction transaction, Guid id, string reason) =>
        DatabaseConnections.Execute(connection, transaction,
            "UPDATE schedule_state SET reason_code=$0,waiting=0 WHERE occurrence_id=$1 AND waiting=1;", reason, id);

    internal static long SettingsRevision(SqliteConnection connection, SqliteTransaction transaction, Guid occurrence)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT settings_revision FROM schedule_state WHERE occurrence_id=$0 AND minute_id IS NOT NULL;", occurrence.ToString("D"));
        return command.ExecuteScalar() is long revision ? revision : throw ScheduleMinuteCodec.Invalid();
    }

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value, ScheduleMinuteCodec.Options);
}

internal sealed record ScheduleMinuteDocument(Guid InstanceId, DateTimeOffset ObservedAtUtc, long SettingsRevision, ScheduleMinuteScan Scan);

internal static class ScheduleMinuteCodec
{
    internal const string Subject = "host:scheduler";
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    internal static Guid OperationId(Guid instance, long minute) => new(
        SHA256.HashData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"nexus.schedule.minute/1/{instance:D}/{minute}"))).AsSpan(0, 16), bigEndian: true);
    internal static IOException Invalid() => new("schedule_minute_metadata_unbound");
}
