using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using System.Runtime.Versioning;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Extensibility.Scheduling;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

internal sealed record WorkEffectKey(string ExtensionId, string Field, string ActivityId, string LocalDate, string Family);
internal sealed record WorkEffectOwner(Guid OperationId, string ProviderId, Guid TaskId, Guid RunId, Guid AttemptId, Guid SecretId, long SecretRevision);
internal sealed record WorkEffectClaim(Guid Id, WorkEffectKey Key, Guid? ParentId, string RoleId, string ServerId, WorkEffectOwner Owner);
internal sealed record WorkEffectCloser(Guid OperationId, Guid RunId, Guid AttemptId);
internal sealed record WorkClaimOwnership(Guid ClaimId, long Ordinal, WorkEffectOwner Owner, WorkEffectCloser? Closed);

internal sealed record WorkEffectBinding(WorkEffectClaim Claim, IInstalledWork Work, SecretFieldKey Key, Guid SecretId, long SecretRevision,
    Extensibility.Scheduling.WorkEffectState State, long Epoch, bool IsPersisted);
internal sealed record PreparedEffectRotation(SecretFieldKey Key, Guid BeforeId, long BeforeRevision, string Family);
internal sealed record CompletedEffectRotation(PreparedEffectRotation Before, Guid AfterId, long AfterRevision);

[SupportedOSPlatform("windows")]
internal sealed class WorkEffectPort(RuntimeInstance instance, NexusStateDatabase database, ResourceLeaseManager resources,
    InstalledExtensionConsumption consumption, PersistentScheduleService scheduling, ExtensionSecretPort secrets,
    SecretFieldService secretStore, string extensionId, bool allowed) : IWorkEffects
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, WorkEffectBinding> _bindings = [];

    internal async ValueTask<IReadOnlyList<PreparedEffectRotation>> PrepareRotationAsync(IReadOnlyList<SecretDocumentEdit> edits, CancellationToken cancellation)
    {
        if (consumption.Work is not { } work) return [];
        WorkEffectBinding[] bindings;
        lock (_gate) bindings = _bindings.Values.Where(item => ReferenceEquals(item.Work, work) && item.IsPersisted).ToArray();
        if (bindings.Length == 0) return [];
        using var lifetime = Linked(cancellation); using var root = Reserve(work);
        return await PrepareAsync(work, bindings, edits, lifetime.Token).ConfigureAwait(false);
    }

    internal async ValueTask FinishRotationAsync(Guid operationId, IReadOnlyList<PreparedEffectRotation> prepared, CancellationToken cancellation)
    {
        if (prepared.Count == 0) return;
        var work = Actual(); using var lifetime = Linked(cancellation); using var root = Reserve(work);
        var results = await FinishAsync(operationId, consumption.SubjectId, work, prepared, lifetime.Token).ConfigureAwait(false);
        lock (_gate)
            foreach (var id in _bindings.Keys.ToArray())
            {
                var binding = _bindings[id];
                var result = results.SingleOrDefault(value => value.Before.Key == binding.Key && value.Before.BeforeId == binding.SecretId &&
                    value.Before.BeforeRevision == binding.SecretRevision);
                if (ReferenceEquals(binding.Work, work) && result is not null)
                    _bindings[id] = binding with { SecretId = result.AfterId, SecretRevision = result.AfterRevision };
            }
        lifetime.Token.ThrowIfCancellationRequested(); work.RequireCurrent();
    }

    private async ValueTask<IReadOnlyList<PreparedEffectRotation>> PrepareAsync(IInstalledWork work, IReadOnlyList<WorkEffectBinding> bindings,
        IReadOnlyList<SecretDocumentEdit> edits, CancellationToken cancellation)
    {
        var result = new List<PreparedEffectRotation>();
        foreach (var group in bindings.GroupBy(binding => binding.Key))
        {
            var edit = edits.SingleOrDefault(item => item.SubjectId == group.Key.SubjectId && item.Field == group.Key.Field);
            if (edit is null || edit.Disposition == SecretDisposition.Keep) continue;
            if (edit.Disposition != SecretDisposition.Set || edit.Value is null) throw new UnauthorizedAccessException("work_effect_rotation_forbidden");
            var current = await secretStore.GetStateAsync(group.Key, cancellation).ConfigureAwait(false);
            if (!current.IsReadable || current.SecretId is not { } id || current.Revision != edit.ExpectedRevision ||
                group.Any(binding => binding.SecretId != id || binding.SecretRevision != current.Revision))
                throw new IOException("work_effect_secret_changed");
            using var before = await secretStore.ReadAsync(group.Key, cancellation).ConfigureAwait(false);
            work.RequireCurrent();
            if (!work.CanRotateIdentity(group.Key.Field, before, edit.Value)) throw new UnauthorizedAccessException("work_effect_rotation_forbidden");
            var family = Family(work, group.Key, before);
            if (!CredentialIdentity.Matches(family, Family(work, group.Key, edit.Value)) || group.Any(binding => binding.Claim.Key.Family != family))
                throw new UnauthorizedAccessException("work_effect_rotation_identity_changed");
            cancellation.ThrowIfCancellationRequested(); work.RequireCurrent();
            result.Add(new(group.Key, id, current.Revision, family));
        }
        return result;
    }

    private async ValueTask<IReadOnlyList<CompletedEffectRotation>> FinishAsync(Guid operationId, string subject, IInstalledWork work,
        IReadOnlyList<PreparedEffectRotation> prepared, CancellationToken cancellation)
    {
        if (prepared.Count == 0) return [];
        SecretDocumentReceipt source;
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
        {
            source = SecretDocumentRows.Find(connection, null, operationId) ?? throw Invalid();
            using var transaction = DatabaseConnections.BeginRead(connection);
            _ = SecretDocumentRows.ReadCommit(connection, transaction, source);
            if (source.SubjectId != subject ||
                source.ExtensionId != prepared[0].Key.ExtensionId) throw Invalid();
        }
        var results = new List<CompletedEffectRotation>();
        foreach (var item in prepared)
        {
            var change = source.Secrets.SingleOrDefault(value => value.SubjectId == item.Key.SubjectId && value.Field == item.Key.Field);
            if (change is null || change.Disposition != SecretDisposition.Set || change.Before.SecretId != item.BeforeId ||
                change.Before.Revision != item.BeforeRevision || change.After.SecretId is not { } afterId ||
                change.After.Revision != item.BeforeRevision + 1) throw Invalid();
            var current = await secretStore.GetStateAsync(item.Key, cancellation).ConfigureAwait(false);
            if (current.SecretId != afterId || current.Revision != change.After.Revision || !current.IsReadable)
                throw new IOException("work_effect_secret_changed");
            using var material = await secretStore.ReadAsync(item.Key, cancellation).ConfigureAwait(false);
            if (!CredentialIdentity.Matches(item.Family, Family(work, item.Key, material))) throw Invalid();
            results.Add(new(item, afterId, current.Revision));
        }
        work.RequireCurrent();
        cancellation.ThrowIfCancellationRequested();
        return results;
    }

    private string Family(IInstalledWork work, SecretFieldKey key, SecretValue material, string? version = null)
    {
        using var projected = work.ProjectIdentity(key.Field, material);
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        return CredentialIdentity.Identity(instance, connection, key, version ?? work.RequireIdentity(), projected);
    }

    public async ValueTask<WorkEffectLease> BeginAsync(string field, long expectedSecretRevision, string activityId, CancellationToken cancellationToken)
    {
        Token(activityId, 80, false); if (expectedSecretRevision < 1) throw new ArgumentException("work_effect_secret_revision_invalid");
        using var use = await consumption.BeginAsync(cancellationToken).ConfigureAwait(false);
        var work = Actual(); using var lifetime = Linked(cancellationToken);
        var key = secrets.Authorize(work.TaskId, field, SecretAccessKind.Read);
        using var root = Reserve(work);
        var status = await secretStore.GetStateAsync(key, lifetime.Token).ConfigureAwait(false);
        if (status.Revision != expectedSecretRevision || !status.IsReadable || status.SecretId is not { } secretId)
            throw new IOException("work_effect_secret_changed");
        using var material = await secretStore.ReadAsync(key, lifetime.Token).ConfigureAwait(false);
        var version = work.RequireIdentity();
        var family = Family(work, key, material, version);
        var owner = Owner(work, secretId, status.Revision);
        var effectKey = new WorkEffectKey(extensionId, field, activityId, work.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), family);
        await RequireSecretAsync(key, secretId, status.Revision, use, lifetime.Token).ConfigureAwait(false);
        _ = scheduling.ObserveEffectOwner(extensionId, owner.ProviderId, owner.TaskId, owner.OperationId, owner.RunId, owner.AttemptId, work, lifetime.Token);
        var claim = database.Write((connection, transaction) =>
        {
            use.RequireCurrent(); lifetime.Token.ThrowIfCancellationRequested();
            Pin(connection, transaction, extensionId, field, version);
            var saved = Find(connection, transaction, effectKey, "", "");
            if (saved is not null) return saved;
            var created = new WorkEffectClaim(Guid.NewGuid(), effectKey, null, "", "", owner);
            Insert(connection, transaction, created); _ = SetOwner(connection, transaction, created.Id, 1, owner); return created;
        }, false);
        var activity = ReadActivity(claim, owner, work, use, lifetime.Token);
        use.RequireCurrent(); return Bind(claim, work, key, secretId, status.Revision, activity.State, activity.Epoch, true);
    }

    public async ValueTask<WorkEffectLease> AcquireAsync(Guid activityLeaseId, string roleId, string serverId, CancellationToken cancellationToken)
    {
        Token(roleId, 128, false); Token(serverId, 128, empty: true);
        using var use = await consumption.BeginAsync(cancellationToken).ConfigureAwait(false);
        var work = Actual(); var parent = Require(activityLeaseId, work);
        if (parent.Claim.ParentId is not null || parent.State is WorkEffectState.Busy or WorkEffectState.Confirmed)
            throw new UnauthorizedAccessException("work_effect_parent_unavailable");
        using var lifetime = Linked(cancellationToken); using var root = Reserve(work);
        await RequireSecretAsync(parent.Key, parent.SecretId, parent.SecretRevision, use, lifetime.Token).ConfigureAwait(false);
        var found = database.Write((connection, transaction) =>
        {
            use.RequireCurrent(); lifetime.Token.ThrowIfCancellationRequested();
            var epoch = RequireOwner(connection, transaction, parent.Claim.Id, parent.Epoch);
            if (epoch.Closed is not null)
                throw new UnauthorizedAccessException("work_effect_parent_completed");
            var saved = Find(connection, transaction, parent.Claim.Key, roleId, serverId);
            if (saved is not null)
            {
                if (saved.ParentId != parent.Claim.Id) throw Invalid();
                return (Claim: saved, Persisted: true);
            }
            var created = new WorkEffectClaim(Guid.NewGuid(), parent.Claim.Key, parent.Claim.Id, roleId, serverId,
                Owner(work, parent.SecretId, parent.SecretRevision));
            if (parent.State == WorkEffectState.Unknown) return (Claim: created, Persisted: false);
            if (epoch.Owner.OperationId != work.OperationId) throw new UnauthorizedAccessException("work_effect_epoch_unbound");
            Insert(connection, transaction, created); return (Claim: created, Persisted: true);
        }, false);
        var claim = found.Claim;
        var state = found.Persisted ? State(claim, work, lifetime.Token) : WorkEffectState.Unknown;
        if (parent.State == WorkEffectState.Unknown && state == WorkEffectState.New) state = WorkEffectState.Unknown;
        use.RequireCurrent(); return Bind(claim, work, parent.Key, parent.SecretId, parent.SecretRevision, state, parent.Epoch, found.Persisted);
    }

    public ValueTask SubmittedAsync(Guid leaseId, CancellationToken cancellationToken) => ChangeAsync(leaseId, "submitted", null, false, cancellationToken);
    public ValueTask ConfirmedAsync(Guid leaseId, string evidenceCode, CancellationToken cancellationToken)
    { Token(evidenceCode, 80, false); return ChangeAsync(leaseId, "confirmed", evidenceCode, false, cancellationToken); }
    public ValueTask CompleteAsync(Guid activityLeaseId, CancellationToken cancellationToken) =>
        ChangeAsync(activityLeaseId, "confirmed", "all_roles_confirmed", true, cancellationToken);

    private async ValueTask ChangeAsync(Guid leaseId, string kind, string? evidence, bool complete, CancellationToken cancellationToken)
    {
        using var use = await consumption.BeginAsync(cancellationToken).ConfigureAwait(false);
        var work = Actual(); var binding = Require(leaseId, work);
        if (binding.State == WorkEffectState.Busy || complete != (binding.Claim.ParentId is null) || kind == "submitted" && binding.State != WorkEffectState.New)
            throw new UnauthorizedAccessException("work_effect_transition_forbidden");
        using var lifetime = Linked(cancellationToken); using var root = Reserve(work);
        await RequireSecretAsync(binding.Key, binding.SecretId, binding.SecretRevision, use, lifetime.Token).ConfigureAwait(false);
        database.Write((connection, transaction) =>
        {
            use.RequireCurrent(); lifetime.Token.ThrowIfCancellationRequested();
            var rootId = binding.Claim.ParentId ?? binding.Claim.Id;
            var epoch = RequireOwner(connection, transaction, rootId, binding.Epoch);
            var claim = binding.Claim;
            if (binding.IsPersisted)
            { if (Require(connection, transaction, claim.Id) != claim) throw Invalid(); }
            else
            {
                if (kind != "confirmed" || epoch.Closed is not null) throw new UnauthorizedAccessException("work_effect_confirmation_unbound");
                var existing = Find(connection, transaction, claim.Key, claim.RoleId, claim.ServerId);
                if (existing is not null)
                {
                    if (existing.ParentId == claim.ParentId && State(connection, transaction, existing.Id) == "confirmed") return false;
                    throw new IOException("work_effect_role_changed");
                }
                Insert(connection, transaction, claim);
            }
            var state = State(connection, transaction, claim.Id);
            if (kind == "submitted" && (epoch.Closed is not null || epoch.Owner.OperationId != work.OperationId || state != "acquired" || !Owns(claim, work)))
                throw new UnauthorizedAccessException("work_effect_submission_forbidden");
            if (complete)
            {
                if (epoch.Closed is not null) return false;
                if (!RolesConfirmed(connection, transaction, claim.Id))
                    throw new IOException("work_effect_roles_unconfirmed");
                if (state != "confirmed") SetState(connection, transaction, claim.Id, kind, evidence);
                CloseOwner(connection, transaction, epoch, new(work.OperationId, work.FrozenInvocation.RunId, work.FrozenInvocation.AttemptId)); return true;
            }
            if (state == "confirmed") return false;
            if (epoch.Closed is not null) throw new UnauthorizedAccessException("work_effect_parent_completed");
            SetState(connection, transaction, claim.Id, kind, evidence); return true;
        }, false);
        use.RequireCurrent();
    }

    private WorkEffectState State(WorkEffectClaim claim, IInstalledWork work, CancellationToken cancellation)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        var state = State(connection, null, claim.Id);
        var owner = claim.Owner;
        var stopped = scheduling.ObserveEffectOwner(extensionId, owner.ProviderId, owner.TaskId, owner.OperationId, owner.RunId, owner.AttemptId, work, cancellation);
        if (state == "confirmed") return WorkEffectState.Confirmed;
        if (Owns(claim, work)) return state == "acquired" ? WorkEffectState.New : WorkEffectState.Unknown;
        return stopped ? WorkEffectState.Unknown : WorkEffectState.Busy;
    }

    private (long Epoch, WorkEffectState State) ReadActivity(WorkEffectClaim claim, WorkEffectOwner owner, IInstalledWork work,
        InstalledExtensionConsumption.Use use, CancellationToken cancellation)
    {
        WorkClaimOwnership epoch;
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true)) epoch = ReadOwner(connection, null, claim.Id);
        if (epoch.Closed?.OperationId == work.OperationId) return (epoch.Ordinal, WorkEffectState.Confirmed);
        if (epoch.Closed is null && epoch.Owner.OperationId == work.OperationId) return (epoch.Ordinal, WorkEffectState.New);
        var operation = epoch.Closed?.OperationId ?? epoch.Owner.OperationId;
        var run = epoch.Closed?.RunId ?? epoch.Owner.RunId; var attempt = epoch.Closed?.AttemptId ?? epoch.Owner.AttemptId;
        var stopped = scheduling.ObserveEffectOperation(extensionId, operation, run, attempt, work, cancellation);
        if (!stopped) return (epoch.Ordinal, WorkEffectState.Busy);
        if (epoch.Closed is null) return (epoch.Ordinal, WorkEffectState.Unknown);
        var next = database.Write((connection, transaction) =>
        {
            use.RequireCurrent(); cancellation.ThrowIfCancellationRequested();
            if (ReadOwner(connection, transaction, claim.Id) != epoch) throw new IOException("work_effect_epoch_changed");
            return SetOwner(connection, transaction, claim.Id, epoch.Ordinal + 1, owner);
        }, false);
        return (next.Ordinal, WorkEffectState.New);
    }

    private WorkEffectLease Bind(WorkEffectClaim claim, IInstalledWork work, SecretFieldKey key, Guid secretId, long revision, WorkEffectState state,
        long epoch, bool persisted)
    {
        var id = Guid.NewGuid(); var lifetime = consumption.CallbackLifetime;
        lock (_gate)
        {
            if (_bindings.Count >= 4096) throw new IOException("work_effect_lease_limit");
            _bindings.Add(id, new(claim, work, key, secretId, revision, state, epoch, persisted));
        }
        lifetime.Register(() => { lock (_gate) _bindings.Remove(id); });
        lifetime.ThrowIfCancellationRequested(); work.RequireCurrent(); return new(id, state);
    }

    private WorkEffectBinding Require(Guid id, IInstalledWork actual)
    {
        lock (_gate)
        {
            if (!_bindings.TryGetValue(id, out var binding) || !ReferenceEquals(binding.Work, actual))
                throw new UnauthorizedAccessException("work_effect_lease_unbound");
            return binding;
        }
    }

    private IInstalledWork Actual()
    {
        if (!allowed) throw new UnauthorizedAccessException("schedule_register_capability_required");
        var work = consumption.Work ?? throw new UnauthorizedAccessException("work_callback_required");
        work.RequireCurrent(); return work;
    }

    private ResourceOperationLease Reserve(IInstalledWork work) => resources.TryContinueRun(work.Activity, Guid.NewGuid(),
        [new("secrets:fields", ResourceClaimMode.Reference), new("scheduling:state", ResourceClaimMode.Mutation)]).Lease ??
        throw new IOException("work_effect_resources_unavailable");

    private async ValueTask RequireSecretAsync(SecretFieldKey key, Guid id, long revision, InstalledExtensionConsumption.Use use, CancellationToken cancellation)
    {
        use.RequireCurrent(); _ = secrets.Authorize(key.SubjectId, key.Field, SecretAccessKind.Read);
        var actual = await secretStore.GetStateAsync(key, cancellation).ConfigureAwait(false);
        if (actual.SecretId != id || actual.Revision != revision || !actual.IsReadable) throw new IOException("work_effect_secret_changed");
        cancellation.ThrowIfCancellationRequested(); use.RequireCurrent();
    }

    private CancellationTokenSource Linked(CancellationToken cancellation) => CancellationTokenSource.CreateLinkedTokenSource(cancellation, consumption.CallbackLifetime);
    private static bool Owns(WorkEffectClaim claim, IInstalledWork work) => claim.Owner.OperationId == work.OperationId &&
        claim.Owner.RunId == work.FrozenInvocation.RunId && claim.Owner.AttemptId == work.FrozenInvocation.AttemptId;
    private static WorkEffectOwner Owner(IInstalledWork work, Guid secretId, long revision) => new(work.OperationId, work.ProviderId,
        work.TaskId, work.FrozenInvocation.RunId, work.FrozenInvocation.AttemptId, secretId, revision);
    private static void Token(string value, int max, bool empty)
    {
        if (value is null || value.Length > max || !empty && value.Length == 0 || value.Any(c => c is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.' or ':')))
            throw new ArgumentException("work_effect_identifier_invalid");
    }

    private static void Pin(SqliteConnection connection, SqliteTransaction transaction, string extensionId, string field, string version)
    {
        var key = $"identity/{extensionId}/{field}";
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO plugin_work_runs(run_key,kind,extension_id,payload_json) VALUES($0,'identity',$1,$2)
            ON CONFLICT(run_key) DO NOTHING;
            """, key, extensionId, Encode(version));
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT payload_json FROM plugin_work_runs WHERE run_key=$0;", key);
        if (!Equals(command.ExecuteScalar(), Encode(version))) throw new IOException("work_identity_migration_required");
    }

    private static WorkEffectClaim? Find(SqliteConnection connection, SqliteTransaction? transaction, WorkEffectKey key, string roleId, string serverId)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT payload_json FROM plugin_work_runs WHERE effect_key=$0;", EffectKey(key, roleId, serverId));
        return command.ExecuteScalar() is string json ? Decode<WorkEffectClaim>(json) : null;
    }

    private static WorkEffectClaim Require(SqliteConnection connection, SqliteTransaction? transaction, Guid id)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT payload_json FROM plugin_work_runs WHERE run_key=$0 AND kind='effect';", RunKey(id));
        return command.ExecuteScalar() is string json ? Decode<WorkEffectClaim>(json) : throw Invalid();
    }

    private static void Insert(SqliteConnection connection, SqliteTransaction transaction, WorkEffectClaim claim)
    {
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO plugin_work_runs(run_key,kind,extension_id,payload_json,effect_key,parent_key,effect_status)
            VALUES($0,'effect',$1,$2,$3,$4,'acquired');
            """, RunKey(claim.Id), claim.Key.ExtensionId, Encode(claim), EffectKey(claim.Key, claim.RoleId, claim.ServerId),
            claim.ParentId is { } parent ? RunKey(parent) : null);
    }

    private static string State(SqliteConnection connection, SqliteTransaction? transaction, Guid id)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT effect_status FROM plugin_work_runs WHERE run_key=$0;", RunKey(id));
        return command.ExecuteScalar() as string ?? throw Invalid();
    }

    private static void SetState(SqliteConnection connection, SqliteTransaction transaction, Guid id, string state, string? evidence) =>
        DatabaseConnections.Execute(connection, transaction,
            "UPDATE plugin_work_runs SET effect_status=$0,evidence_code=$1 WHERE run_key=$2 AND kind='effect';", state, evidence, RunKey(id));

    private static bool RolesConfirmed(SqliteConnection connection, SqliteTransaction transaction, Guid id)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT count(*) BETWEEN 1 AND 1024 AND min(effect_status='confirmed')
            FROM plugin_work_runs WHERE parent_key=$0;
            """, RunKey(id));
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture) == 1;
    }

    private static WorkClaimOwnership ReadOwner(SqliteConnection connection, SqliteTransaction? transaction, Guid claim)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT owner_json FROM plugin_work_runs WHERE run_key=$0 AND kind='effect';", RunKey(claim));
        return command.ExecuteScalar() is string json ? Decode<WorkClaimOwnership>(json) : throw Invalid();
    }

    private static WorkClaimOwnership SetOwner(SqliteConnection connection, SqliteTransaction transaction, Guid claim,
        long ordinal, WorkEffectOwner owner)
    {
        if (ordinal is < 1 or > 4096) throw new IOException("work_effect_owner_limit");
        var saved = new WorkClaimOwnership(claim, ordinal, owner, null);
        WriteOwner(connection, transaction, saved);
        return saved;
    }

    private static WorkClaimOwnership RequireOwner(SqliteConnection connection, SqliteTransaction? transaction, Guid root, long ordinal)
    {
        var actual = ReadOwner(connection, transaction, root);
        if (actual.Ordinal != ordinal) throw new UnauthorizedAccessException("work_effect_owner_changed");
        return actual;
    }

    private static void CloseOwner(SqliteConnection connection, SqliteTransaction transaction, WorkClaimOwnership owner, WorkEffectCloser closer)
    {
        if (owner.Closed is null) WriteOwner(connection, transaction, owner with { Closed = closer });
    }

    private static void WriteOwner(SqliteConnection connection, SqliteTransaction transaction, WorkClaimOwnership owner)
    {
        if (DatabaseConnections.Execute(connection, transaction,
            "UPDATE plugin_work_runs SET owner_json=$0 WHERE run_key=$1 AND kind='effect';", Encode(owner), RunKey(owner.ClaimId)) != 1)
            throw Invalid();
    }

    private static string RunKey(Guid id) => $"effect/{id:D}";
    private static string EffectKey(WorkEffectKey key, string roleId, string serverId) => Encode(new { key, roleId, serverId });
    private static string Encode<T>(T value) => PluginWorkRuns.Encode(value);
    private static T Decode<T>(string json) where T : class => JsonSerializer.Deserialize<T>(json, RuntimeDocumentFile.Json) ?? throw Invalid();
    internal static IOException Invalid() => new("work_effect_facts_unverified");
}
