using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Extensibility.Scheduling;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
internal sealed class WorkEffectPort(RuntimeInstance instance, NexusStateDatabase database, ResourceLeaseManager resources,
    InstalledExtensionConsumption consumption, PersistentScheduleService scheduling, ExtensionSecretPort secrets,
    SecretFieldService secretStore, string extensionId, bool allowed) : IWorkEffects
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Lease> _leases = [];
    private sealed record EffectKey(string ExtensionId, string Field, string ActivityId, string LocalDate, string Family);
    private sealed record Owner(Guid OperationId, string ProviderId, Guid TaskId, Guid RunId, Guid AttemptId);
    private sealed record Effect(Guid Id, EffectKey Key, Guid? ParentId, string RoleId, string ServerId, Owner Owner);
    private sealed record Lease(IInstalledWork Work, Effect Effect, WorkEffectState State);
    private static string Row(Guid id) => $"effect/{id:D}";
    private static string Key(Effect effect) => PluginWorkRuns.Encode(new { key = effect.Key, roleId = effect.RoleId, serverId = effect.ServerId });

    public async ValueTask<WorkEffectLease> BeginAsync(string field, long expectedSecretRevision, string activityId, CancellationToken cancellationToken)
    {
        RequireToken(activityId, 80);
        if (expectedSecretRevision < 1) throw new ArgumentException("work_effect_secret_revision_invalid");
        using var use = await consumption.BeginAsync(cancellationToken).ConfigureAwait(false);
        var work = CurrentWork();
        using var reservation = Reserve(work);
        using var cancellation = Linked(cancellationToken);
        var owner = Origin(work);
        var version = work.RequireIdentity();
        var family = await ReadFamilyAsync(work, field, version, expectedSecretRevision, cancellation.Token).ConfigureAwait(false);
        var key = new EffectKey(extensionId, field, activityId, work.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), family);
        var candidate = new Effect(Guid.NewGuid(), key, null, "", "", owner);
        _ = OwnerStopped(owner, work, cancellation.Token);
        var saved = database.Write((connection, transaction) =>
        {
            use.RequireCurrent();
            cancellation.Token.ThrowIfCancellationRequested();
            PinIdentity(connection, transaction, field, version);
            var existing = Find(connection, transaction, candidate);
            if (existing.HasValue) return existing.Value;
            Insert(connection, transaction, candidate, "acquired", null);
            return (Effect: candidate, Status: "acquired");
        }, false);
        use.RequireCurrent();
        return Bind(work, saved.Effect, Resolve(saved, work, cancellation.Token));
    }

    public async ValueTask<WorkEffectLease> AcquireAsync(Guid activityLeaseId, string roleId, string serverId, CancellationToken cancellationToken)
    {
        RequireToken(roleId, 128);
        RequireToken(serverId, 128, allowEmpty: true);
        using var use = await consumption.BeginAsync(cancellationToken).ConfigureAwait(false);
        var parent = Require(activityLeaseId);
        if (parent.Effect.ParentId is not null || parent.State is WorkEffectState.Busy or WorkEffectState.Confirmed)
            throw new UnauthorizedAccessException("work_effect_parent_unavailable");
        using var reservation = Reserve(parent.Work);
        using var cancellation = Linked(cancellationToken);
        await RequireFamilyAsync(parent, cancellation.Token).ConfigureAwait(false);
        var candidate = new Effect(Guid.NewGuid(), parent.Effect.Key, parent.Effect.Id, roleId, serverId, Origin(parent.Work));
        var saved = database.Write<(Effect Effect, string Status)?>((connection, transaction) =>
        {
            use.RequireCurrent();
            cancellation.Token.ThrowIfCancellationRequested();
            if (Find(connection, transaction, parent.Effect) is not { Status: "acquired" } parentRow ||
                parentRow.Effect != parent.Effect) throw new IOException("work_effect_parent_completed");
            var existing = Find(connection, transaction, candidate);
            if (existing.HasValue) return existing;
            if (parent.State == WorkEffectState.Unknown) return null;
            Insert(connection, transaction, candidate, "acquired", null);
            return (candidate, "acquired");
        }, false);
        use.RequireCurrent();
        if (saved is not { } row) return Bind(parent.Work, candidate, WorkEffectState.Unknown);
        if (row.Effect.ParentId != candidate.ParentId) throw Invalid();
        var state = Resolve(row, parent.Work, cancellation.Token);
        if (state == WorkEffectState.New && parent.State == WorkEffectState.Unknown) state = WorkEffectState.Unknown;
        return Bind(parent.Work, row.Effect, state);
    }

    public ValueTask SubmittedAsync(Guid leaseId, CancellationToken cancellationToken) =>
        ChangeAsync(leaseId, "submitted", null, complete: false, cancellationToken);

    public ValueTask ConfirmedAsync(Guid leaseId, string evidenceCode, CancellationToken cancellationToken)
    {
        RequireToken(evidenceCode, 80);
        return ChangeAsync(leaseId, "confirmed", evidenceCode, complete: false, cancellationToken);
    }

    public ValueTask CompleteAsync(Guid activityLeaseId, CancellationToken cancellationToken) =>
        ChangeAsync(activityLeaseId, "confirmed", "all_roles_confirmed", complete: true, cancellationToken);

    private async ValueTask ChangeAsync(Guid leaseId, string status, string? evidence, bool complete, CancellationToken cancellationToken)
    {
        using var use = await consumption.BeginAsync(cancellationToken).ConfigureAwait(false);
        var lease = Require(leaseId);
        var effect = lease.Effect;
        if (lease.State == WorkEffectState.Busy || complete != (effect.ParentId is null) ||
            status == "submitted" && lease.State != WorkEffectState.New)
            throw new UnauthorizedAccessException("work_effect_transition_forbidden");
        using var reservation = Reserve(lease.Work);
        using var cancellation = Linked(cancellationToken);
        await RequireFamilyAsync(lease, cancellation.Token).ConfigureAwait(false);
        database.Write((connection, transaction) =>
        {
            use.RequireCurrent();
            cancellation.Token.ThrowIfCancellationRequested();
            var saved = Find(connection, transaction, effect);
            if (saved is { Status: "confirmed" }) return false;
            if (effect.ParentId is { } parent && ReadStatus(connection, transaction, parent) != "acquired")
                throw new UnauthorizedAccessException("work_effect_parent_completed");
            if (saved is null)
            {
                if (complete || status != "confirmed" || lease.State != WorkEffectState.Unknown) throw Invalid();
                Insert(connection, transaction, effect, status, evidence);
                return true;
            }
            if (saved.Value.Effect != effect) throw Invalid();
            if (status == "submitted" && (saved.Value.Status != "acquired" || effect.Owner != Origin(lease.Work)))
                throw new UnauthorizedAccessException("work_effect_submission_forbidden");
            if (complete)
            {
                using var roles = DatabaseConnections.Command(connection, transaction, """
                    SELECT count(*) BETWEEN 1 AND 1024 AND min(effect_status='confirmed')
                    FROM plugin_work_runs WHERE parent_key=$0;
                    """, Row(effect.Id));
                if (roles.ExecuteScalar() is not 1L) throw new IOException("work_effect_roles_unconfirmed");
            }
            DatabaseConnections.Execute(connection, transaction,
                "UPDATE plugin_work_runs SET effect_status=$0,evidence_code=$1 WHERE run_key=$2;", status, evidence, Row(effect.Id));
            return true;
        }, false);
        use.RequireCurrent();
    }

    private WorkEffectState Resolve((Effect Effect, string Status) row, IInstalledWork work, CancellationToken cancellation)
    {
        if (row.Status == "confirmed") return WorkEffectState.Confirmed;
        if (row.Effect.Owner == Origin(work)) return row.Status == "acquired" ? WorkEffectState.New : WorkEffectState.Unknown;
        return OwnerStopped(row.Effect.Owner, work, cancellation) ? WorkEffectState.Unknown : WorkEffectState.Busy;
    }

    private bool OwnerStopped(Owner owner, IInstalledWork work, CancellationToken cancellation) =>
        scheduling.ObserveEffectOwner(extensionId, owner.ProviderId, owner.TaskId, owner.OperationId, owner.RunId, owner.AttemptId, work, cancellation);

    private async ValueTask RequireFamilyAsync(Lease lease, CancellationToken cancellation)
    {
        var key = lease.Effect.Key;
        var family = await ReadFamilyAsync(lease.Work, key.Field, lease.Work.RequireIdentity(), null, cancellation).ConfigureAwait(false);
        if (!CredentialIdentity.Matches(key.Family, family)) throw new IOException("work_effect_secret_changed");
    }

    private async ValueTask<string> ReadFamilyAsync(IInstalledWork work, string field, string version, long? revision, CancellationToken cancellation)
    {
        var key = secrets.Authorize(work.TaskId, field, SecretAccessKind.Read);
        var before = await secretStore.GetStateAsync(key, cancellation).ConfigureAwait(false);
        if (!before.IsReadable || revision is { } expected && before.Revision != expected)
            throw new IOException("work_effect_secret_changed");
        using var material = await secretStore.ReadAsync(key, cancellation).ConfigureAwait(false);
        var after = await secretStore.GetStateAsync(key, cancellation).ConfigureAwait(false);
        if (!after.IsReadable || before.SecretId != after.SecretId || before.Revision != after.Revision)
            throw new IOException("work_effect_secret_changed");
        using var projected = work.ProjectIdentity(field, material);
        using var connection = database.Open();
        return CredentialIdentity.Identity(instance, connection, key, version, projected);
    }

    private void PinIdentity(SqliteConnection connection, SqliteTransaction transaction, string field, string version)
    {
        var key = $"identity/{extensionId}/{field}";
        var payload = PluginWorkRuns.Encode(version);
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO plugin_work_runs(run_key,kind,extension_id,payload_json) VALUES($0,'identity',$1,$2)
            ON CONFLICT(run_key) DO NOTHING;
            """, key, extensionId, payload);
        using var command = DatabaseConnections.Command(connection, transaction, "SELECT payload_json FROM plugin_work_runs WHERE run_key=$0;", key);
        if (!Equals(command.ExecuteScalar(), payload)) throw new IOException("work_identity_migration_required");
    }

    private static (Effect Effect, string Status)? Find(SqliteConnection connection, SqliteTransaction transaction, Effect effect)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT payload_json,effect_status FROM plugin_work_runs WHERE kind='effect' AND effect_key=$0;", Key(effect));
        using var row = command.ExecuteReader();
        return row.Read() ? (JsonSerializer.Deserialize<Effect>(row.GetString(0), RuntimeDocumentFile.Json) ?? throw Invalid(), row.GetString(1)) : null;
    }

    private static string? ReadStatus(SqliteConnection connection, SqliteTransaction transaction, Guid id)
    {
        using var command = DatabaseConnections.Command(connection, transaction, "SELECT effect_status FROM plugin_work_runs WHERE run_key=$0;", Row(id));
        return command.ExecuteScalar() as string;
    }

    private static void Insert(SqliteConnection connection, SqliteTransaction transaction, Effect effect, string status, string? evidence) =>
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO plugin_work_runs(run_key,kind,extension_id,payload_json,effect_key,parent_key,effect_status,evidence_code)
            VALUES($0,'effect',$1,$2,$3,$4,$5,$6);
            """, Row(effect.Id), effect.Key.ExtensionId, PluginWorkRuns.Encode(effect), Key(effect),
            effect.ParentId is { } parent ? Row(parent) : null, status, evidence);

    private WorkEffectLease Bind(IInstalledWork work, Effect effect, WorkEffectState state)
    {
        var id = Guid.NewGuid();
        lock (_gate)
        {
            if (_leases.Count >= 4096) throw new IOException("work_effect_lease_limit");
            _leases.Add(id, new(work, effect, state));
        }
        var lifetime = consumption.CallbackLifetime;
        lifetime.Register(() => { lock (_gate) _leases.Remove(id); });
        lifetime.ThrowIfCancellationRequested();
        return new(id, state);
    }

    private Lease Require(Guid id)
    {
        var work = CurrentWork();
        lock (_gate)
            return _leases.TryGetValue(id, out var lease) && ReferenceEquals(lease.Work, work) ? lease :
                throw new UnauthorizedAccessException("work_effect_lease_unbound");
    }

    private IInstalledWork CurrentWork()
    {
        if (!allowed) throw new UnauthorizedAccessException("schedule_register_capability_required");
        var work = consumption.Work ?? throw new UnauthorizedAccessException("work_callback_required");
        work.RequireCurrent();
        return work;
    }

    private ResourceOperationLease Reserve(IInstalledWork work) => resources.TryContinueRun(work.Activity, Guid.NewGuid(),
        [new("secrets:fields", ResourceClaimMode.Reference), new("scheduling:state", ResourceClaimMode.Mutation)]).Lease ??
        throw new IOException("work_effect_resources_unavailable");

    private CancellationTokenSource Linked(CancellationToken cancellation) =>
        CancellationTokenSource.CreateLinkedTokenSource(cancellation, consumption.CallbackLifetime);

    private static Owner Origin(IInstalledWork work) =>
        new(work.OperationId, work.ProviderId, work.TaskId, work.FrozenInvocation.RunId, work.FrozenInvocation.AttemptId);

    private static void RequireToken(string value, int maximum, bool allowEmpty = false)
    {
        if (value is null || !allowEmpty && value.Length == 0 || value.Length > maximum ||
            value.Any(character => character is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.' or ':')))
            throw new ArgumentException("work_effect_identifier_invalid");
    }

    private static IOException Invalid() => new("work_effect_facts_unverified");
}
