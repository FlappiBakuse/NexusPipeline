using NexusPipeline.Platform.Composition;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Scheduling;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Scheduling;

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class StartupQueueStore(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
    ResourceLeaseManager resources, TimeProvider clock)
{
    internal StartupQueueBatch Commit()
    {
        RequireInstance();
        var admission = resources.TryAcquire(lease.StartupGeneration,
            [new("scheduling:state", ResourceClaimMode.Mutation), new("automation:definitions", ResourceClaimMode.Reference),
                new("settings:host", ResourceClaimMode.Reference)]);
        using var root = admission.Lease ?? throw new ScheduleResourceUnavailable(admission);
        return CommitUnderRoot(root);
    }

    internal StartupQueueBatch CommitUnderRoot(ResourceOperationLease root)
    {
        RequireInstance();
        using var held = root.Borrow(resources, root.OperationId,
            [new("scheduling:state", ResourceClaimMode.Mutation), new("automation:definitions", ResourceClaimMode.Reference),
                new("settings:host", ResourceClaimMode.Reference)]);
        return held.Use(() => CommitOwned(root));
    }

    private StartupQueueBatch CommitOwned(ResourceOperationLease root)
    {
        var committed = lease.PublishExecution(() => database.Write((connection, transaction) =>
        {
            var prior = StartupQueueRows.ReadBatch(connection, transaction, lease.StartupGeneration, instance.InstanceId);
            if (prior is not null) return prior;
            var catalog = database.AutomationConfig.Read(connection, transaction).Catalog;
            var settings = HostSettingsRows.ReadCurrent(connection, transaction);
            HostSettingsRows.EnsureFrozen(connection, transaction, settings);
            var batch = StartupQueuePolicy.Freeze(instance.InstanceId, lease.StartupGeneration, catalog, settings.Revision, clock.GetUtcNow());
            StartupQueueRows.Insert(connection, transaction, batch);
            return StartupQueueRows.ReadBatch(connection, transaction, lease.StartupGeneration, instance.InstanceId) ?? throw StartupQueueRows.Invalid();
        }, false));
        lease.PublishExecution(() => ScheduleQueuedActivities.RegisterWaiting(instance, database, lease, resources, root));
        return committed;
    }

    internal IReadOnlyList<SavedStartupQueue> ReadWaiting(int limit)
    {
        RequireInstance();
        if (limit is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(limit));
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT c.occurrence_id FROM main.startup_queue c LEFT JOIN main.operations o ON o.operation_id=c.start_operation_id WHERE c.generation=$generation AND o.operation_id IS NULL AND c.reason_code IS NULL ORDER BY c.queue_id LIMIT $limit;";
        command.Parameters.AddWithValue("$generation", lease.StartupGeneration.ToString("D")); command.Parameters.AddWithValue("$limit", limit);
        var ids = new List<Guid>();
        using (var reader = command.ExecuteReader()) while (reader.Read()) ids.Add(Guid.Parse(reader.GetString(0)));
        if (ids.Count == 0) return [];
        var batch = StartupQueueRows.ReadBatch(connection, transaction, lease.StartupGeneration, instance.InstanceId) ?? throw StartupQueueRows.Invalid();
        return ids.Select(id => StartupQueueRows.Read(connection, transaction, id, instance.InstanceId, batch)).ToArray();
    }

    internal void Block(SavedStartupQueue expected, string reason)
    {
        RequireInstance(); StartupQueueRows.RequireReason(reason);
        if (expected.Batch.InstanceId != instance.InstanceId || expected.Batch.Generation != lease.StartupGeneration) throw StartupQueueRows.Invalid();
        using var origin = PreparedExecutionOrigin.CaptureStartup(instance, database, lease, expected.Occurrence.OccurrenceId, allowBlocked: true, revalidate: false);
        using var root = origin.AcquireMetadata(resources);
        lease.PublishExecution(() =>
        {
            var blocked = database.Write((connection, transaction) =>
            {
                var actual = StartupQueueRows.Read(connection, transaction, expected.Occurrence.OccurrenceId, instance.InstanceId, null);
                if (StartupQueueRows.Encode(actual.Batch) != StartupQueueRows.Encode(expected.Batch) || actual.Occurrence != expected.Occurrence)
                    throw StartupQueueRows.Invalid();
                using var command = connection.CreateCommand(); command.Transaction = transaction;
                command.CommandText = "UPDATE startup_queue SET reason_code=$reason WHERE occurrence_id=$id AND reason_code IS NULL AND NOT EXISTS(SELECT 1 FROM operations WHERE operation_id=$start);";
                command.Parameters.AddWithValue("$id", actual.Occurrence.OccurrenceId.ToString("D"));
                command.Parameters.AddWithValue("$reason", reason); command.Parameters.AddWithValue("$start", actual.Occurrence.StartOperationId.ToString("D"));
                command.ExecuteNonQuery();
                return StartupQueueRows.Read(connection, transaction, expected.Occurrence.OccurrenceId, instance.InstanceId, null).BlockReason is not null;
            }, false);
            if (blocked) { lease.RunBudgets.ReleaseBlockedStartup(database, expected.Occurrence.OccurrenceId); origin.ReleaseBlocked(resources); }
        });
    }

    internal void RetirePriorOwners()
    {
        RequireInstance();
        lease.PublishExecution(() => database.Write((connection, transaction) =>
        {
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "UPDATE startup_queue SET reason_code='startup_owner_restarted' WHERE generation<>$generation AND reason_code IS NULL AND NOT EXISTS(SELECT 1 FROM operations o WHERE o.operation_id=startup_queue.start_operation_id);";
            command.Parameters.AddWithValue("$generation", lease.StartupGeneration.ToString("D")); command.ExecuteNonQuery(); return true;
        }, false));
    }

    internal bool HasPending()
    {
        RequireInstance();
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT NOT EXISTS(SELECT 1 FROM main.startup_queue WHERE occurrence_id=$generation AND generation IS NULL) OR EXISTS(SELECT 1 FROM main.startup_queue c LEFT JOIN main.operations o ON o.operation_id=c.start_operation_id WHERE c.generation=$generation AND o.operation_id IS NULL AND c.reason_code IS NULL);";
        command.Parameters.AddWithValue("$generation", lease.StartupGeneration.ToString("D"));
        return (long)command.ExecuteScalar()! != 0;
    }

    private void RequireInstance()
    {
        lease.VerifyHeld(instance);
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot ||
            !StringComparer.OrdinalIgnoreCase.Equals(database.DatabasePath, DatabaseLayout.RuntimePath(instance)))
            throw StartupQueueRows.Invalid();
    }
}

internal sealed record SavedStartupQueue(StartupQueueBatch Batch, StartupQueueOccurrence Occurrence, string? BlockReason)
{
    internal const string Subject = "host:scheduler";
}
internal static class StartupQueueRows
{
    internal static string Encode(StartupQueueBatch batch) => JsonSerializer.Serialize(batch, RuntimeDocumentFile.Json);

    internal static StartupQueueBatch? ReadBatch(SqliteConnection connection, SqliteTransaction transaction, Guid generation, Guid instance)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT document_json FROM startup_queue WHERE occurrence_id=$0 AND generation IS NULL;", generation.ToString("D"));
        if (command.ExecuteScalar() is not string json) return null;
        var saved = JsonSerializer.Deserialize<StartupQueueBatch>(json, RuntimeDocumentFile.Json) ?? throw Invalid();
        if (saved.InstanceId != instance || saved.Generation != generation) throw Invalid();
        return saved;
    }

    internal static SavedStartupQueue Read(SqliteConnection connection, SqliteTransaction transaction, Guid occurrence, Guid instance,
        StartupQueueBatch? batch)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT generation,reason_code,run_id,start_operation_id FROM startup_queue WHERE occurrence_id=$0 AND generation IS NOT NULL;", occurrence.ToString("D"));
        Guid generation, run, start;
        string? reason;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) throw Invalid();
            generation = Guid.Parse(row.GetString(0));
            reason = row.IsDBNull(1) ? null : row.GetString(1);
            run = Guid.Parse(row.GetString(2));
            start = Guid.Parse(row.GetString(3));
        }
        batch ??= ReadBatch(connection, transaction, generation, instance) ?? throw Invalid();
        var item = batch.Occurrences.SingleOrDefault(item => item.OccurrenceId == occurrence) ?? throw Invalid();
        if (batch.Generation != generation || batch.InstanceId != instance || run != item.RunId || start != item.StartOperationId) throw Invalid();
        if (reason is not null) RequireReason(reason);
        return new(batch, item, reason);
    }

    internal static void Insert(SqliteConnection connection, SqliteTransaction transaction, StartupQueueBatch batch)
    {
        DatabaseConnections.Execute(connection, transaction, "INSERT INTO startup_queue(occurrence_id,document_json) VALUES($0,$1);",
            batch.Generation, Encode(batch));
        foreach (var item in batch.Occurrences)
            DatabaseConnections.Execute(connection, transaction, """
                INSERT INTO startup_queue(occurrence_id,generation,queue_id,run_id,start_operation_id)
                VALUES($0,$1,$2,$3,$4);
                """, item.OccurrenceId, batch.Generation, item.QueueId, item.RunId, item.StartOperationId);
    }

    internal static void RequireReason(string reason)
    {
        if (reason is not ("startup_owner_restarted" or "schedule_definition_changed" or "schedule_definition_deleted" or
            "schedule_settings_changed" or "schedule_inputs_unavailable" or "schedule_budget_continuity_unknown")) throw Invalid();
    }

    internal static IOException Invalid() => new("startup_queue_metadata_unbound");
}

[SupportedOSPlatform("windows")]
internal sealed class StartupQueueDispatch(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
    StartupQueueStore store, ExecutionAdmissionService execution, TimeProvider clock)
{
    private bool _registered;
    private bool _drained;
    internal void Initialize()
    {
        if (!_registered) { _ = store.Commit(); _registered = true; }
    }

    internal void Tick(CancellationToken cancellation, bool canCommit, List<Task>? conflicts)
    {
        cancellation.ThrowIfCancellationRequested();
        if (canCommit) Initialize();
        if (_drained) return;
        var waiting = store.ReadWaiting(64);
        // A committed generation freezes its occurrences; accepted and blocked members never wait again.
        if (_registered && waiting.Count == 0) _drained = true;
        foreach (var saved in waiting)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                using var origin = PreparedExecutionOrigin.CaptureStartup(instance, database, lease, saved.Occurrence.OccurrenceId, revalidate: true, allowBlocked: false);
                _ = execution.StartScheduled(origin, clock.GetUtcNow());
            }
            catch (ExecutionSelectionException failure) when (failure.Message is "execution_resource_conflict" or "execution_host_unavailable" or "execution_admission_inbox_full" or
                "execution_catalog_revision_conflict" or "execution_settings_revision_conflict")
            { if (failure.AdmissionAvailable is { } available) conflicts?.Add(available); }
            catch (ExecutionSelectionException failure)
            {
                store.Block(saved, failure.Message == "execution_settings_revision_conflict" ? "schedule_settings_changed" : "schedule_definition_changed");
            }
            catch (ConfigurationException) { store.Block(saved, "schedule_inputs_unavailable"); }
            catch (IOException failure) when (failure.Message == "execution_budget_continuity_unknown")
            { store.Block(saved, "schedule_budget_continuity_unknown"); }
            catch (IOException failure) when (failure.Message is "execution_image_changed" or "execution_directory_changed" or
                "execution_physical_claims_changed" or "execution_extension_provider_unavailable")
            { store.Block(saved, "schedule_inputs_unavailable"); }
        }
    }
}
