using System.Globalization;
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

internal sealed record ScheduledProviderDocument(Guid OperationId, DateTimeOffset ObservedAtUtc, long PlansRevision, string ExtensionId, string ProviderId,
    FrozenScheduledInvocation Invocation, WorkTaskPlan Task, JournalWriter Creator, Guid OwnerGeneration,
    DateOnly HostLocalDate, string HostTimeZoneId)
{
    internal Guid OwnerTaskId => Task.OwnerTaskId ?? Task.TaskId;
}

internal sealed record ScheduledProviderClose(string ReasonCode);
internal sealed record ScheduledProviderState(ScheduledProviderDocument Source, WorkRunBegin? Begin,
    ScheduledProviderClose? Close, WorkRunResult? Result);

[SupportedOSPlatform("windows")]
internal sealed class ScheduledProviderPublication(RuntimeInstance instance, NexusStateDatabase database,
    InstanceLease lease, ResourceLeaseManager resources, TimeProvider clock)
{
    internal AcceptedProviderInvocation? Accept(ObservedWorkPlans plans, ScheduledProviderOccurrence occurrence,
        ExecutionTimeBudget budget, DateTimeOffset observedAt, CancellationToken stopping, ObservedManualTask? manual)
    {
        lease.VerifyHeld(instance);
        stopping.ThrowIfCancellationRequested();
        var entry = plans.Entry;
        if (occurrence.Task.OwnerTaskId is not null)
        {
            if (manual is null || !ReferenceEquals(manual.Entry, entry)) throw PluginWorkRuns.ScheduledUnavailable();
            ManualWorkPolicy.RequirePlan(manual.Task, occurrence.Task);
        }
        else if (manual is not null || entry.SupportsManual) throw PluginWorkRuns.ScheduledUnavailable();

        var operation = occurrence.Invocation.OccurrenceId;
        var claim = resources.TryAcquire(operation, AcceptedProviderInvocation.Claims(entry.ExtensionId));
        using var root = claim.Lease ?? throw new ScheduleResourceUnavailable(claim);
        return lease.PublishExecution(() =>
        {
            var now = clock.GetUtcNow();
            if (now.Offset != TimeSpan.Zero || now.ToUnixTimeSeconds() / 60 != occurrence.TriggerUtcMinute ||
                budget.Read().IsExhausted) return null;
            var source = new ScheduledProviderDocument(operation, observedAt, plans.Plans.Revision, entry.ExtensionId, entry.ProviderId, occurrence.Invocation,
                occurrence.Task, JournalWriterRegistration.CurrentWriter, lease.StartupGeneration,
                WorkCalendar.Date(observedAt, clock.LocalTimeZone), clock.LocalTimeZone.Id);
            var minuteId = ScheduleMinuteCodec.OperationId(instance.InstanceId, occurrence.TriggerUtcMinute);
            var accepted = AcceptedProviderInvocation.Accept(this, root, resources, source, entry, budget);
            try
            {
                var inserted = database.Write((connection, transaction) =>
                {
                    stopping.ThrowIfCancellationRequested();
                    entry.Use(() => true);
                    if (clock.GetUtcNow().ToUnixTimeSeconds() / 60 != occurrence.TriggerUtcMinute || budget.Read().IsExhausted)
                        throw new IOException("scheduled_provider_minute_elapsed");
                    if (PluginWorkRuns.ReadScheduled(connection, transaction, operation) is not null) return false;
                    var minute = ScheduleMinuteRows.ReadMinute(connection, transaction, minuteId, instance.InstanceId);
                    if (minute?.ObservedAtUtc != observedAt || minute?.Scan.HighestUtcMinute != occurrence.TriggerUtcMinute)
                        throw PluginWorkRuns.ScheduledUnavailable();
                    ScheduleWaitingCapacity.RequireCapacity(connection, transaction, 1);
                    var json = PluginWorkRuns.Encode(source);
                    if (!OperationRows.Accept(connection, transaction,
                        new(operation, "host:scheduled-provider", PluginWorkRuns.Digest(json), "schedule.provider-invoke"), now).IsNew)
                        throw new OperationConflictException();
                    DatabaseConnections.Execute(connection, transaction, """
                        INSERT INTO plugin_work_runs(run_key,kind,operation_id,minute_id,extension_id,provider_id,task_id,owner_task_id,
                            local_date,local_minute,payload_json)
                        VALUES($0,'scheduled',$0,$1,$2,$3,$4,$5,$6,$7,$8);
                        """, operation, minuteId, entry.ExtensionId, entry.ProviderId, occurrence.Task.TaskId, source.OwnerTaskId,
                        occurrence.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), occurrence.Task.LocalMinute, json);
                    return true;
                }, false);
                if (inserted) return accepted;
            }
            catch
            {
                accepted.Activity.Dispose();
                accepted.Cancellation.Dispose();
                throw;
            }
            accepted.Activity.Dispose();
            accepted.Cancellation.Dispose();
            return null;
        });
    }

    internal bool ReconcilePendingOwners()
    {
        lease.VerifyHeld(instance);
        var verified = true;
        foreach (var state in PluginWorkRuns.ScheduledRuns(database, pendingOnly: true))
        {
            var creator = state.Source.Creator.Process;
            if (WriterStopEvidence.ObserveProcess(creator) != WriterState.Stopped)
            {
                verified = false;
                continue;
            }
            using var root = resources.TryAcquire(Guid.NewGuid(), [new("scheduling:state", ResourceClaimMode.Mutation)]).Lease ??
                throw new IOException("schedule_admission_blocked");
            lease.PublishExecution(() => database.Write((connection, transaction) =>
            {
                if (WriterStopEvidence.ObserveProcess(creator) != WriterState.Stopped)
                    throw new IOException("scheduled_provider_owner_unconfirmed");
                var current = PluginWorkRuns.ReadScheduled(connection, transaction, state.Source.OperationId) ?? throw PluginWorkRuns.ScheduledUnavailable();
                if (current.Result is not null) return current;
                var close = current.Close ?? new ScheduledProviderClose("scheduled_provider_owner_lost");
                CloseInside(connection, transaction, current.Source.OperationId, close);
                return CompleteInside(connection, transaction, current with { Close = close }, null, null);
            }, false));
        }
        return verified;
    }

    internal ScheduledProviderState Read(AcceptedProviderInvocation invocation)
    {
        using var connection = database.Open();
        return ReadInside(invocation, connection, null);
    }

    internal void RequireOpen(AcceptedProviderInvocation invocation, SqliteConnection connection, SqliteTransaction transaction)
    {
        invocation.Use(this, () => true);
        var state = ReadInside(invocation, connection, transaction);
        if (state.Close is not null || state.Result is not null || state.Begin is null)
            throw new IOException("scheduled_provider_dispatch_closed");
    }

    internal void Begin(AcceptedProviderInvocation invocation) => Publish(invocation, (connection, transaction) =>
    {
        invocation.Use(this, () => true);
        var now = clock.GetUtcNow();
        if (now < invocation.Source.ObservedAtUtc) throw new IOException("scheduled_provider_clock_regressed");
        var begin = new WorkRunBegin(now, invocation.Budget.Read().ConsumedMilliseconds);
        if (DatabaseConnections.Execute(connection, transaction, """
            UPDATE plugin_work_runs SET begin_json=$0 WHERE operation_id=$1 AND kind='scheduled'
              AND begin_json IS NULL AND close_json IS NULL AND result_json IS NULL;
            """, PluginWorkRuns.Encode(begin), invocation.Source.OperationId) != 1)
            throw new IOException("scheduled_provider_dispatch_closed");
        return true;
    });

    internal void Close(AcceptedProviderInvocation invocation, string reason) => Publish(invocation, (connection, transaction) =>
        CloseInside(connection, transaction, invocation.Source.OperationId, new(reason)));

    internal ScheduledProviderState Complete(AcceptedProviderInvocation invocation, ScheduledBusinessResult? returned) =>
        Publish(invocation, (connection, transaction) =>
        {
            var state = ReadInside(invocation, connection, transaction);
            if (state.Result is not null) return state;
            if (state.Close is null && returned is not null)
            {
                try { invocation.Use(this, () => true); }
                catch (Exception error) when (error is IOException or InvalidOperationException) { returned = null; }
            }
            return CompleteInside(connection, transaction, state, returned, invocation.Budget.Read().ConsumedMilliseconds);
        });

    private ScheduledProviderState CompleteInside(SqliteConnection connection, SqliteTransaction transaction, ScheduledProviderState state,
        ScheduledBusinessResult? returned, long? consumed)
    {
        var now = clock.GetUtcNow();
        var regressed = now < state.Source.ObservedAtUtc || now < state.Begin?.ObservedAtUtc;
        if (state.Begin is null || state.Close is not null || regressed) returned = null;
        var completion = state.Begin is null ? "notStarted" : returned is null ? "unknown" : "returned";
        var result = new WorkRunResult(completion, returned, consumed, now, regressed,
            returned?.ReasonCode ?? state.Close?.ReasonCode ?? "scheduled_provider_callback_unverified");
        PluginWorkRuns.Complete(connection, transaction, state.Source.OperationId, PluginWorkRuns.Encode(result));
        return state with { Result = result };
    }

    private static int CloseInside(SqliteConnection connection, SqliteTransaction transaction, Guid operation, ScheduledProviderClose close) =>
        DatabaseConnections.Execute(connection, transaction, """
            UPDATE plugin_work_runs SET close_json=$0 WHERE operation_id=$1 AND kind='scheduled'
              AND close_json IS NULL AND result_json IS NULL;
            """, PluginWorkRuns.Encode(close), operation);

    private ScheduledProviderState ReadInside(AcceptedProviderInvocation invocation, SqliteConnection connection, SqliteTransaction? transaction)
    {
        lease.VerifyHeld(instance);
        var state = PluginWorkRuns.ReadScheduled(connection, transaction, invocation.Source.OperationId) ?? throw PluginWorkRuns.ScheduledUnavailable();
        if (state.Source.Creator != JournalWriterRegistration.CurrentWriter || state.Source.OwnerGeneration != lease.StartupGeneration)
            throw PluginWorkRuns.ScheduledUnavailable();
        return state;
    }

    private T Publish<T>(AcceptedProviderInvocation invocation, Func<SqliteConnection, SqliteTransaction, T> effect)
    {
        lease.VerifyHeld(instance);
        using var root = resources.TryContinueRun(invocation.Activity, invocation.Source.OperationId,
            [new("scheduling:state", ResourceClaimMode.Mutation), new("extension:" + invocation.Entry.ExtensionId, ResourceClaimMode.Reference)]).Lease ??
            throw new IOException("schedule_admission_blocked");
        return lease.PublishExecution(() => database.Write(effect, false));
    }
}
