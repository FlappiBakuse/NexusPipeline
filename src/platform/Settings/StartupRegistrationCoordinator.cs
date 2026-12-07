using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Settings;

internal sealed record StartupRegistrationChange(bool Enable, StartupRegistrationCommand Command, ProcessIdentity Creator);

[SupportedOSPlatform("windows")]
public sealed class StartupRegistrationCoordinator
{
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly InstanceLease _lease;
    private readonly RecoveryIndex _index;
    private readonly IStartupRegistrationEffects _effects;
    private readonly StartupRegistrationCommand _template;
    private int _registeredEnabled;
    private StartupEffectStatus? _pending;

    public StartupRegistrationCoordinator(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        RecoveryIndex index, IStartupRegistrationEffects effects, StartupRegistrationCommand template)
    {
        lease.VerifyHeld(instance);
        StartupRegistrationPolicy.Validate(template);
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot ||
            template.Definition.InstanceId != instance.InstanceId)
            throw new IOException("startup_coordinator_instance_unbound");
        _instance = instance;
        _database = database;
        _lease = lease;
        _index = index;
        _effects = effects;
        _template = template;
        var state = Read(database);
        _registeredEnabled = state.Current is null ? 0 : 1;
        PublishPending(state.Pending?.Status);
    }

    private sealed record PendingRegistration(StartupEffectStatus Status, StartupRegistrationCommand Command, ProcessIdentity Creator);

    internal StartupRegistrationChange Prepare(OperationIdentity operation, HostSettingsSnapshot before, HostSettingsChange change)
    {
        _lease.VerifyHeld(_instance);
        _ = HostSettingsPolicy.Next(before, change.ExpectedRevision, change.Values);
        var state = Read(_database);
        if (state.Pending is not null) throw new HostSettingsException("settings_startup_recovery_required");
        var command = state.Current ?? _template;
        if (_effects.Inspect(command.Definition).State == StartupRegistrationState.Foreign)
            throw new HostSettingsException("startup_registration_foreign");
        if (change.Values.AutoStart) _effects.ValidateOnly(command.Definition);
        return new(change.Values.AutoStart, command, ProcessIdentityReader.Read(Environment.ProcessId));
    }

    internal static bool HasPending(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT pending_json IS NOT NULL FROM main.startup_registration_current WHERE singleton=1;");
        return command.ExecuteScalar() is 1L;
    }

    internal static void Stage(SqliteConnection connection, SqliteTransaction transaction,
        StartupRegistrationChange change, StartupEffectStatus status) =>
        DatabaseConnections.Execute(connection, transaction,
            "UPDATE main.startup_registration_current SET pending_json=$0 WHERE singleton=1;",
            RuntimeDocumentFile.Encode(new PendingRegistration(status, change.Command, change.Creator)));

    public bool ReadRegisteredEnabled()
    {
        _lease.VerifyHeld(_instance);
        return Volatile.Read(ref _registeredEnabled) != 0;
    }

    public StartupEffectStatus? ReadPendingStatus()
    {
        _lease.VerifyHeld(_instance);
        return Volatile.Read(ref _pending);
    }

    internal void RefreshRegistration()
    {
        _lease.VerifyHeld(_instance);
        var current = Read(_database).Current;
        var observed = current is null ? StartupRegistrationState.Missing : _effects.Inspect(current.Definition).State;
        if (observed == StartupRegistrationState.Foreign) throw new IOException("startup_registration_foreign");
        Volatile.Write(ref _registeredEnabled, observed == StartupRegistrationState.Matches ? 1 : 0);
    }

    internal StartupEffectStatus Apply(StartupEffectStatus status, ResourceOperationLease resources)
    {
        _lease.RequireReal();
        if (!resources.IsActive || resources.OperationId != status.OperationId ||
            !new[] { "settings:host", "system:startup" }.All(key =>
                resources.Claims.Any(claim => claim.ResourceKey == key && claim.Mode == ResourceClaimMode.Mutation)))
            throw new IOException("startup_effect_resource_lease_required");
        var pending = Read(_database).Pending;
        if (pending is null || pending.Status != status || pending.Creator != ProcessIdentityReader.Read(Environment.ProcessId))
            throw new IOException("startup_effect_creator_unbound");
        PublishPending(status);
        try
        {
            if (status.Enable) _effects.CreateIfMissing(pending.Command);
            else _effects.RemoveIfMatching(pending.Command.Definition);
            if (!Satisfied(_effects, pending)) return status;
        }
        catch (Exception error) when (IsEffectFailure(error)) { return status; }

        Complete(_database, pending);
        Volatile.Write(ref _registeredEnabled, status.Enable ? 1 : 0);
        PublishPending(null);
        return status with { State = StartupEffectState.Completed };
    }

    public static void VerifyReadOnly(NexusStateDatabase database)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        HostSettingsRows.VerifyFrozenCurrent(connection);
        var pending = Read(database).Pending;
        if (pending is not null && WriterStopEvidence.ObserveProcess(pending.Creator) != WriterState.Stopped)
            throw new IOException("startup_effect_creator_not_stopped");
    }

    public static void ReconcileStopped(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        RecoveryIndex index, IStartupRegistrationInspector inspector)
    {
        lease.VerifyHeld(instance);
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot)
            throw new IOException("startup_reconciliation_instance_unbound");
        VerifyReadOnly(database);
        var pending = Read(database).Pending;
        if (pending is not null)
        {
            var satisfied = false;
            try { satisfied = Satisfied(inspector, pending); }
            catch (Exception error) when (IsEffectFailure(error)) { }
            if (satisfied) { Complete(database, pending); pending = null; }
        }
        PublishHolds(index, pending?.Status);
    }

    private static (StartupRegistrationCommand? Current, PendingRegistration? Pending) Read(NexusStateDatabase database)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = DatabaseConnections.Command(connection, null,
            "SELECT command_json,pending_json FROM main.startup_registration_current WHERE singleton=1;");
        using var row = command.ExecuteReader();
        if (!row.Read()) throw new IOException("startup_registration_current_missing");
        var current = row.IsDBNull(0) ? null : Decode<StartupRegistrationCommand>((byte[])row[0]);
        var pending = row.IsDBNull(1) ? null : Decode<PendingRegistration>((byte[])row[1]);
        foreach (var registration in new[] { current, pending?.Command }.OfType<StartupRegistrationCommand>())
        {
            StartupRegistrationPolicy.Validate(registration);
            if (registration.Definition.InstanceId != database.InstanceId)
                throw new IOException("startup_registration_instance_unbound");
        }
        return (current, pending);
    }

    private static T Decode<T>(byte[] bytes) where T : class
    {
        using var json = StrictJson.Parse(bytes);
        return json.RootElement.Deserialize<T>(RuntimeDocumentFile.Json) ?? throw new IOException("startup_registration_invalid");
    }

    private static void Complete(NexusStateDatabase database, PendingRegistration pending) =>
        database.Write((connection, transaction) =>
        {
            var saved = HostSettingsRows.ReadCurrent(connection, transaction);
            if (saved.Revision != pending.Status.SettingsRevision || saved.Values.AutoStart != pending.Status.Enable)
                throw new IOException("startup_registration_saved_settings_changed");
            DatabaseConnections.Execute(connection, transaction,
                "UPDATE main.startup_registration_current SET command_json=$0,pending_json=NULL WHERE singleton=1;",
                pending.Status.Enable ? RuntimeDocumentFile.Encode(pending.Command) : DBNull.Value);
            DatabaseConnections.Execute(connection, transaction,
                "UPDATE main.operation_deduplication SET receipt_json=json_set(receipt_json,'$.startupEffect.state',json($0)) WHERE operation_id=$1;",
                JsonSerializer.Serialize(StartupEffectState.Completed, RuntimeDocumentFile.Json),
                pending.Status.OperationId.ToString("D"));
            return DatabaseConnections.Execute(connection, transaction,
                "UPDATE main.operations SET status='completed' WHERE operation_id=$0;", pending.Status.OperationId.ToString("D"));
        }, durable: true);

    private void PublishPending(StartupEffectStatus? status)
    {
        Volatile.Write(ref _pending, status);
        PublishHolds(_index, status);
    }

    private static void PublishHolds(RecoveryIndex index, StartupEffectStatus? status) =>
        index.UpdateResourceHolds(RecoveryHoldOwner.StartupRegistration, status is null ? [] :
            [new(status.OperationId, "settings:host", "startup_effect_pending"), new(status.OperationId, "system:startup", "startup_effect_pending")]);

    private static bool Satisfied(IStartupRegistrationInspector inspector, PendingRegistration pending) =>
        inspector.Inspect(pending.Command.Definition).State ==
            (pending.Status.Enable ? StartupRegistrationState.Matches : StartupRegistrationState.Missing);

    private static bool IsEffectFailure(Exception error) => error is IOException or UnauthorizedAccessException
        or System.ComponentModel.Win32Exception or System.Runtime.InteropServices.COMException or HostSettingsException;
}
