using System.Collections.Immutable;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Scheduling;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Scheduling;

internal sealed record ManualWorkDocument(Guid OperationId, string CallerSubject, Guid ClientId, string ExtensionId, string ProviderId,
    Guid OwnerGeneration, DateTimeOffset ObservedAtUtc, DateOnly LocalDate, string LocalTimeZoneId, ManualWorkTask Task,
    FrozenScheduledInvocation Invocation, JournalWriter Creator);
internal sealed record ManualWorkState(ManualWorkDocument Source, WorkRunBegin? Begin, WorkRunResult? Result);

[SupportedOSPlatform("windows")]
internal sealed class ManualWorkStore(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
    ResourceLeaseManager resources, TimeProvider clock)
{
    internal ManualWorkState? Lookup(Guid operationId, string caller, string extensionId, string providerId, Guid taskId, long revision)
    {
        lease.VerifyHeld(instance);
        if (operationId == Guid.Empty || string.IsNullOrWhiteSpace(caller) || caller.Length > 256)
            throw new ArgumentException("manual_work_query_invalid");
        using var connection = database.Open();
        using var transaction = DatabaseConnections.BeginRead(connection);
        var state = PluginWorkRuns.ReadManual(connection, transaction, operationId);
        if (state is null)
        {
            using var occupied = DatabaseConnections.Command(connection, transaction,
                "SELECT 1 FROM operations WHERE operation_id=$0;", operationId.ToString("D"));
            if (occupied.ExecuteScalar() is not null) throw new OperationConflictException();
            return null;
        }
        var source = state.Source;
        if (source.CallerSubject != caller || source.ExtensionId != extensionId || source.ProviderId != providerId ||
            source.Task.TaskId != taskId || source.Task.Revision != revision) throw new OperationConflictException();
        return state;
    }

    internal AcceptedManualWork Accept(ObservedManualTask observed, Guid operationId, string caller, Guid clientId,
        DateTimeOffset startedAt, ExecutionTimeBudget budget, Action requireCaller)
    {
        lease.VerifyHeld(instance); requireCaller();
        using var admission = observed.Entry.EnterTask(observed.Task.TaskId);
        using var root = resources.TryAcquire(operationId, AcceptedManualWork.Claims(observed.Entry.ExtensionId)).Lease ??
            throw new IOException("manual_work_admission_blocked");
        return lease.PublishExecution(() =>
        {
            var entry = observed.Entry;
            var invocation = ManualRunPolicy.Freeze(instance.InstanceId, operationId, entry.ExtensionId, entry.ProviderId, observed.Task, startedAt);
            var now = clock.GetUtcNow();
            var source = new ManualWorkDocument(operationId, caller, clientId, entry.ExtensionId, entry.ProviderId,
                lease.StartupGeneration, now, WorkCalendar.Date(now, clock.LocalTimeZone), clock.LocalTimeZone.Id,
                observed.Task, invocation, JournalWriterRegistration.CurrentWriter);
            var accepted = new AcceptedManualWork(this, source, entry, budget, root.AcceptRun(resources, operationId, invocation.RunId));
            try
            {
                database.Write((connection, transaction) =>
                {
                    requireCaller();
                    entry.Use(() => true);
                    admission.Cancellation.ThrowIfCancellationRequested();
                    if (budget.Read().IsExhausted || now < startedAt || now >= invocation.DeadlineUtc)
                        throw new IOException("manual_work_deadline");
                    using var pending = DatabaseConnections.Command(connection, transaction,
                        "SELECT count(*) FROM plugin_work_runs WHERE kind='manual' AND result_json IS NULL;");
                    if ((long)pending.ExecuteScalar()! >= 4096) throw new IOException("manual_work_capacity");
                    var json = PluginWorkRuns.Encode(source);
                    var digest = PluginWorkRuns.Digest(json);
                    if (!OperationRows.Accept(connection, transaction, new(operationId, caller, digest, "manual.work-run"), now).IsNew)
                        throw new OperationConflictException();
                    DatabaseConnections.Execute(connection, transaction, """
                        INSERT INTO plugin_work_runs(run_key,kind,operation_id,extension_id,provider_id,task_id,owner_task_id,payload_json)
                        VALUES($0,'manual',$0,$1,$2,$3,$3,$4);
                        """, operationId, entry.ExtensionId, entry.ProviderId, observed.Task.TaskId, json);
                    return true;
                }, false);
                return accepted;
            }
            catch { accepted.Dispose(); throw; }
        });
    }

    internal ManualWorkState Read(AcceptedManualWork work)
    {
        work.RequireOwner(this);
        using var connection = database.Open();
        return PluginWorkRuns.ReadManual(connection, null, work.Source.OperationId) ?? throw PluginWorkRuns.ManualUnavailable();
    }

    internal void Begin(AcceptedManualWork work)
    {
        using var root = AcquireRoot(work);
        lease.PublishExecution(() => database.Write((connection, transaction) =>
        {
            work.Entry.Use(() => true);
            work.Cancellation.Token.ThrowIfCancellationRequested();
            var now = clock.GetUtcNow();
            var budget = work.Budget.Read();
            if (budget.IsExhausted || now < work.Source.ObservedAtUtc || now >= work.Source.Invocation.DeadlineUtc)
                throw new IOException("manual_work_deadline");
            var begin = new WorkRunBegin(now, budget.ConsumedMilliseconds);
            if (DatabaseConnections.Execute(connection, transaction, """
                UPDATE plugin_work_runs SET begin_json=$0 WHERE operation_id=$1 AND kind='manual'
                  AND begin_json IS NULL AND result_json IS NULL;
                """, PluginWorkRuns.Encode(begin), work.Source.OperationId) != 1)
                throw new IOException("manual_work_already_dispatched");
            return true;
        }, false));
    }

    internal ManualWorkState Complete(AcceptedManualWork work, ScheduledBusinessResult? returned, string reason)
    {
        using var root = AcquireRoot(work);
        return lease.PublishExecution(() => database.Write((connection, transaction) =>
        {
            var state = PluginWorkRuns.ReadManual(connection, transaction, work.Source.OperationId) ?? throw PluginWorkRuns.ManualUnavailable();
            var budget = work.Budget.Read();
            if (budget.IsExhausted || work.Cancellation.IsCancellationRequested) returned = null;
            return CompleteInside(connection, transaction, state, returned, reason, budget.ConsumedMilliseconds);
        }, false));
    }

    internal bool ReconcilePriorOwners()
    {
        lease.VerifyHeld(instance);
        var verified = true;
        foreach (var state in PluginWorkRuns.ManualRuns(database, pendingOnly: true))
        {
            var creator = state.Source.Creator.Process;
            if (WriterStopEvidence.ObserveProcess(creator) != WriterState.Stopped)
            {
                verified = false;
                continue;
            }
            using var root = resources.TryAcquire(Guid.NewGuid(), [new("scheduling:state", ResourceClaimMode.Mutation)]).Lease ??
                throw new IOException("manual_work_admission_blocked");
            lease.PublishExecution(() => database.Write((connection, transaction) =>
            {
                if (WriterStopEvidence.ObserveProcess(creator) != WriterState.Stopped)
                    throw new IOException("manual_work_owner_unconfirmed");
                var current = PluginWorkRuns.ReadManual(connection, transaction, state.Source.OperationId) ?? throw PluginWorkRuns.ManualUnavailable();
                return CompleteInside(connection, transaction, current, null, "manual_work_owner_lost", null);
            }, false));
        }
        return verified;
    }

    private ManualWorkState CompleteInside(SqliteConnection connection, SqliteTransaction transaction, ManualWorkState state,
        ScheduledBusinessResult? returned, string reason, long? consumed)
    {
        if (state.Result is not null) return state;
        var now = clock.GetUtcNow();
        var regressed = now < state.Source.ObservedAtUtc || now < state.Begin?.ObservedAtUtc;
        if (state.Begin is null || regressed) returned = null;
        var result = new WorkRunResult(state.Begin is null ? "notStarted" : returned is null ? "unknown" : "returned",
            returned, consumed, now, regressed, reason);
        PluginWorkRuns.Complete(connection, transaction, state.Source.OperationId, PluginWorkRuns.Encode(result));
        return state with { Result = result };
    }

    private ResourceOperationLease AcquireRoot(AcceptedManualWork work)
    {
        lease.VerifyHeld(instance);
        work.RequireOwner(this);
        return resources.TryContinueRun(work.Activity, work.Source.OperationId,
            [new("scheduling:state", ResourceClaimMode.Mutation), new("extension:" + work.Entry.ExtensionId, ResourceClaimMode.Reference)]).Lease ??
            throw new IOException("manual_work_admission_blocked");
    }
}

internal sealed class AcceptedManualWork(ManualWorkStore owner, ManualWorkDocument source, PublishedWorkEntry entry,
    ExecutionTimeBudget budget, AcceptedExecutionRun activity) : IDisposable
{
    internal ManualWorkDocument Source => source;
    internal PublishedWorkEntry Entry => entry;
    internal ExecutionTimeBudget Budget => budget;
    internal AcceptedExecutionRun Activity => activity;
    internal CancellationTokenSource Cancellation { get; } = new();

    internal void RequireOwner(ManualWorkStore expected)
    {
        if (!ReferenceEquals(owner, expected) || !activity.IsActive) throw new UnauthorizedAccessException("manual_work_owner_unbound");
    }

    internal static ImmutableArray<ResourceClaim> Claims(string extension) =>
        [new("scheduling:state", ResourceClaimMode.Mutation), new("extension:" + extension, ResourceClaimMode.Reference),
            new("extension-data:" + extension, ResourceClaimMode.Mutation), new("secrets:fields", ResourceClaimMode.Mutation),
            new("notifications:catalog", ResourceClaimMode.Reference), new("settings:host", ResourceClaimMode.Reference),
            new("runtime:payloads", ResourceClaimMode.Reference)];

    public void Dispose() { activity.Dispose(); Cancellation.Dispose(); }
}
