using System.Runtime.Versioning;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Scheduling;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Extensibility.Protocol;
using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using CoreSubmission = NexusPipeline.Core.Notifications.NotificationSubmission;
using NotificationSubmission = NexusPipeline.Core.Notifications.NotificationSubmission;

namespace NexusPipeline.Platform.Scheduling;

[SupportedOSPlatform("windows")]
internal sealed class ScheduledProviderDispatch : IPlannedInvocationAuthorization, IManualInvocationAuthorization
{
    private const int MaximumConcurrent = 4;
    private readonly object _gate = new();
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly ContractReader _contracts;
    private readonly InstanceLease _lease;
    private readonly ResourceLeaseManager _resources;
    private readonly TimeProvider _clock;
    private readonly ScheduledProviderPublication _publication;
    private readonly Dictionary<Guid, AcceptedProviderInvocation> _held = [];
    private readonly Dictionary<Guid, Task<ScheduledBusinessResult?>> _tasks = [];
    private readonly CancellationTokenSource _stopping = new();
    private long? _scanned;
    private long _planRevision = -1;
    private long _planGeneration;
    private long _observedGeneration;
    private DateTimeOffset? _nextPlanned;
    private bool _waitingForPlanning;
    internal ChangeSignal Changed { get; } = new();
    internal void InvalidatePlans()
    {
        Interlocked.Increment(ref _planGeneration);
        Changed.Pulse();
    }

    internal DateTimeOffset? NextDue(bool canCommit)
    {
        lock (_gate)
        {
            var now = _clock.GetUtcNow();
            return _held.Values.Where(work => !_tasks.ContainsKey(work.Source.Document.OperationId))
                .Select(work => work.Budget.Read().Remaining).Where(remaining => remaining > TimeSpan.Zero)
                .Select(remaining => (DateTimeOffset?)(now + remaining)).Append(canCommit ? _nextPlanned : null).Min();
        }
    }

    private Task? _stopTask;
    private Exception? _cancellationFailure;
    private ManualWorkRuntime? _manual;
    internal ScheduledWorkRegistry Registry { get; }

    internal ScheduledProviderDispatch(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        InstanceLease lease, ResourceLeaseManager resources, TimeProvider clock)
    {
        _instance = instance; _database = database; _contracts = contracts; _lease = lease; _resources = resources; _clock = clock;
        _publication = new(instance, database, contracts, lease, resources, clock); Registry = new(this);
    }

    internal void BindManual(ManualWorkRuntime manual)
    {
        lock (_gate)
        {
            if (_manual is not null || !manual.UsesRegistry(Registry) || _stopping.IsCancellationRequested)
                throw new InvalidOperationException("manual_work_owner_unbound");
            _manual = manual;
        }
    }

    internal async Task TickAsync(bool canCommit, List<Task>? conflicts)
    {
        _lease.VerifyHeld(_instance);
        if (_manual?.FailureCode is { } failure) throw new IOException(failure);
        AcceptedProviderInvocation[] measured;
        lock (_gate) measured = _held.Values.ToArray();
        foreach (var work in measured)
            if (work.Budget.Read().IsExhausted) Close(work, "scheduled_provider_deadline");
        await CollectReturnedAsync().ConfigureAwait(false);
        if (_stopping.IsCancellationRequested) return;
        var now = _clock.GetUtcNow();
        var currentMinute = now.ToUnixTimeSeconds() / 60;
        var planRevision = _database.SchedulePlanRevision;
        var generation = Interlocked.Read(ref _planGeneration);
        var plansChanged = planRevision != _planRevision || generation != _observedGeneration;
        if (canCommit && (plansChanged || _waitingForPlanning || _nextPlanned <= now || _scanned is null))
        {
            ScheduleMinuteDocument? minute;
            using (var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true))
            using (var transaction = DatabaseConnections.BeginRead(connection))
            {
                var current = _clock.GetUtcNow().ToUnixTimeSeconds() / 60;
                minute = ScheduleMinuteRows.ReadMinute(connection, transaction, ScheduleMinuteCodec.OperationId(_instance.InstanceId, current), _instance.InstanceId);
            }
            if (plansChanged || _waitingForPlanning || _scanned is null || currentMinute > _scanned)
                await ScanProviderPlansAsync(minute).ConfigureAwait(false);
        }
        AcceptedProviderInvocation[] pending;
        lock (_gate) pending = _held.Values.Where(item => !_tasks.ContainsKey(item.Source.Document.OperationId)).ToArray();
        foreach (var work in pending)
        {
            lock (_gate) if (_tasks.Count >= MaximumConcurrent) break;
            var state = _publication.Read(work);
            if (state.Result is not null) { Finish(work, null); continue; }
            if (work.Budget.Read().IsExhausted)
            { Close(work, "scheduled_provider_deadline"); Finish(work, null); continue; }
            try
            {
                _publication.Begin(work);
                var task = Task.Run(() => ExecuteAsync(work));
                lock (_gate) _tasks.Add(work.Source.Document.OperationId, task);
                _ = task.ContinueWith(_ => Changed.Pulse(), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            catch (IOException error) when (error.Message == "scheduled_provider_clock_regressed")
            { Close(work, "scheduled_provider_clock_regressed"); Finish(work, null); }
            catch (InvalidOperationException error) when (error.Message is "scheduled_provider_revoked" or "scheduled_provider_unavailable")
            { Close(work, "scheduled_provider_revoked"); Finish(work, null); }
        }

        async Task ScanProviderPlansAsync(ScheduleMinuteDocument? minute)
        {
        var scanningMinute = minute?.Scan.HighestUtcMinute ?? currentMinute;
        var observedAt = minute?.ObservedAtUtc ?? _clock.GetUtcNow();
        var retryMinute = false;
        DateTimeOffset? nextPlanned = null;
        foreach (var entry in Registry.PublishedPlanningEntries())
        {
            if (_stopping.IsCancellationRequested || _clock.GetUtcNow().ToUnixTimeSeconds() / 60 != scanningMinute) break;
            var started = _clock.GetTimestamp();
            var admission = _resources.TryAcquire(Guid.NewGuid(),
                [new("extension:" + entry.ExtensionId, ResourceClaimMode.Reference)]);
            using var reading = admission.Lease;
            if (reading is null) { ObserveConflict(admission.ConflictReleased); continue; }
            using var readDeadline = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token);
            readDeadline.CancelAfter(TimeSpan.FromSeconds(30));
            ObservedWorkPlans plans;
            try { plans = await entry.ReadPlansAsync(readDeadline.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (readDeadline.IsCancellationRequested) { continue; }
            catch (InvalidOperationException error) when (error.Message is "scheduled_provider_revoked" or "scheduled_plans_unavailable") { continue; }
            foreach (var plan in plans.Plans.Tasks.Where(plan => plan.IsEnabled))
            {
                var next = ScheduleMinutePolicy.NextLocalMinute(now, TimeZoneInfo.FindSystemTimeZoneById(plan.TimeZoneId),
                    plan.LocalMinute, plan.Weekdays);
                if (nextPlanned is null || next < nextPlanned) nextPlanned = next;
            }
            if (_clock.GetUtcNow().ToUnixTimeSeconds() / 60 != scanningMinute) break;
            var occurrences = ScheduleMinutePolicy.ProviderOccurrences(_instance.InstanceId, plans, observedAt);
            if (occurrences.Count > 0 && minute is null)
            {
                try { minute = new ScheduleOccurrenceStore(_instance, _database, _lease, _resources, _clock).CommitProviderMinute(scanningMinute); }
                catch (ScheduleResourceUnavailable error) { ObserveConflict(error.Released); continue; }
                if (minute is null) break;
                observedAt = minute.ObservedAtUtc;
                occurrences = ScheduleMinutePolicy.ProviderOccurrences(_instance.InstanceId, plans, observedAt);
            }
            foreach (var occurrence in occurrences)
            {
                lock (_gate) if (_held.Count >= 4096) break;
                var budget = new ExecutionTimeBudget(_clock, started, TimeSpan.FromSeconds(occurrence.Task.TimeoutSeconds), occurrence.Invocation.DeadlineUtc, default);
                var manual = occurrence.Task.OwnerTaskId is not { } ownerId ? null :
                    await entry.ReadManualAsync(ownerId, readDeadline.Token).ConfigureAwait(false) ?? throw ScheduledProviderCodec.Invalid();
                AcceptedProviderInvocation? accepted;
                try { accepted = _publication.Accept(plans, occurrence, budget, observedAt, _stopping.Token, manual); }
                catch (IOException error) when (error.Message == "scheduled_provider_minute_elapsed") { continue; }
                catch (ScheduleResourceUnavailable error) { ObserveConflict(error.Released); continue; }
                if (accepted is not null) lock (_gate) _held.Add(occurrence.Invocation.OccurrenceId, accepted);
            }
        }
        if (!retryMinute) _scanned = scanningMinute;
        _waitingForPlanning = retryMinute;
        _nextPlanned = nextPlanned;
        _planRevision = planRevision;
        _observedGeneration = generation;

        void ObserveConflict(Task? released)
        {
            retryMinute = true;
            if (released is not null) conflicts?.Add(released);
        }
        }
    }

    public void AssertAllowed(FrozenScheduledInvocation invocation, string extensionId, string providerId) =>
        throw new UnauthorizedAccessException("scheduled_planned_context_required");

    public void AssertAllowed(ManualInvocation invocation, string extensionId, string providerId)
    {
        if (_manual is null) throw new UnauthorizedAccessException("manual_work_owner_unavailable");
        _manual.AssertAllowed(invocation, extensionId, providerId);
    }

    public void AssertAllowed(PlannedScheduledInvocation context, string extensionId, string providerId)
    {
        var work = RequireActual(context.Invocation, extensionId, providerId, null);
        if (context.PlansRevision != work.Source.Document.PlansRevision || context.TaskRevision != work.Source.Document.Task.Revision ||
            context.OwnerTaskId != work.Source.Document.Task.OwnerTaskId)
            throw new UnauthorizedAccessException("scheduled_planned_context_unbound");
        work.Entry.RequireExecution(context.OwnerTaskId ?? context.Invocation.SubjectId, context.Invocation.RunId);
        _lease.PublishExecution(() =>
        {
            work.Use(_publication, () => true);
            using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
            using var transaction = DatabaseConnections.BeginRead(connection);
            var verified = new ScheduledProviderEvidence(_instance, _contracts).Read(work.Source.Reference, connection, transaction);
            if (verified.Source.Reference != work.Source.Reference || verified.Source.Document.Creator != JournalWriterRegistration.CurrentWriter ||
                verified.Source.Document.OwnerGeneration != _lease.StartupGeneration) throw ScheduledProviderCodec.Invalid();
            _publication.RequireOpen(work, connection, transaction, requireBegin: true);
        });
    }

    internal AcceptedProviderInvocation RequireActual(FrozenScheduledInvocation invocation, string extensionId,
        string? providerId, ExtensionScope? actualScope)
    {
        AcceptedProviderInvocation? work;
        lock (_gate) _held.TryGetValue(invocation.OccurrenceId, out work);
        if (work is null || !work.Source.Document.Invocation.Matches(invocation) || work.Entry.ExtensionId != extensionId ||
            providerId is not null && work.Entry.ProviderId != providerId || actualScope is not null &&
            (actualScope.ActivationId != work.Entry.ActivationId || !actualScope.IsPublished))
            throw new UnauthorizedAccessException("scheduled_invocation_not_active");
        work.Use(_publication, () => true); return work;
    }

    internal WorkNotificationOrigin BindNotification(ExtensionScope scope, NotificationSubmission submission)
    {
        _lease.VerifyHeld(_instance);
        if (submission.ExtensionId != scope.Activation.ExtensionId) throw new UnauthorizedAccessException("scheduled_invocation_not_active");
        var work = RequireActual(submission.Invocation, submission.ExtensionId, actualScope: scope, providerId: null);
        return new(work.Source.Reference, work.Source.Document.Invocation, work.Activity, work.Budget, _resources,
            AcceptedProviderInvocation.Claims(work.Entry.ExtensionId), "schedule_admission_blocked",
            (connection, transaction) => RequireSubmissionInside(work, scope, connection, transaction));
    }

    private void RequireSubmissionInside(AcceptedProviderInvocation work, ExtensionScope actualScope,
        Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction)
    {
        _ = RequireActual(work.Source.Document.Invocation, work.Entry.ExtensionId, work.Entry.ProviderId, actualScope);
        var verified = new ScheduledProviderEvidence(_instance, _contracts).Read(work.Source.Reference, connection, transaction);
        if (verified.Source.Reference != work.Source.Reference || verified.Source.Document.Creator != JournalWriterRegistration.CurrentWriter ||
                verified.Source.Document.OwnerGeneration != _lease.StartupGeneration) throw ScheduledProviderCodec.Invalid();
        _publication.RequireOpen(work, connection, transaction, requireBegin: true);
    }

    internal ResourceOperationLease AcquireCallbackRoot(AcceptedProviderInvocation work)
    {
        _ = RequireActual(work.Source.Document.Invocation, work.Entry.ExtensionId, work.Entry.ProviderId, null);
        return _resources.TryContinueRun(work.Activity, work.Source.Document.OperationId,
            AcceptedProviderInvocation.CallbackClaims(work.Entry.ExtensionId)).Lease
            ?? throw new IOException("schedule_admission_blocked");
    }

    internal void RequestStop()
    {
        _manual?.RequestStop();
        try { _stopping.Cancel(); }
        catch (AggregateException error) { lock (_gate) _cancellationFailure ??= error; }
    }

    internal Task StopAsync()
    {
        TaskCompletionSource completion;
        lock (_gate)
        {
            if (_stopTask is not null) return _stopTask;
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously); _stopTask = completion.Task;
        }
        _ = StopCoreAsync(completion); return completion.Task;
    }

    private async Task StopCoreAsync(TaskCompletionSource completion)
    {
        var failures = new List<Exception>();
        try
        {
            RequestStop();
            if (_manual is not null)
                try { await _manual.StopAsync().ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            AcceptedProviderInvocation[] all;
            lock (_gate) all = _held.Values.ToArray();
            foreach (var work in all)
                try { Close(work, "scheduled_provider_cancelled"); } catch (Exception error) { failures.Add(error); }
            Task<ScheduledBusinessResult?>[] tasks;
            lock (_gate) tasks = _tasks.Values.ToArray();
            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            try { await CollectReturnedAsync().ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            foreach (var work in all)
                try { if (_publication.Read(work).Result is null) Finish(work, null); } catch (Exception error) { failures.Add(error); }
            lock (_gate) if (_cancellationFailure is { } cancellation) failures.Add(cancellation);
            if (failures.Count != 0) completion.TrySetException(failures);
            else completion.TrySetResult();
        }
        catch (Exception error) { completion.TrySetException(error); }
    }

    private async Task<ScheduledBusinessResult?> ExecuteAsync(AcceptedProviderInvocation work)
    {
        using var root = _resources.TryContinueRun(work.Activity, work.Source.Document.OperationId,
            AcceptedProviderInvocation.CallbackClaims(work.Entry.ExtensionId)).Lease ??
            throw new IOException("schedule_admission_blocked");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token, work.Cancellation.Token);
        deadline.CancelAfter(work.Budget.Read().Remaining);
        try
        {
            return await work.Entry.DispatchPlannedAsync(new(work.Source.Document.Invocation, work.Source.Document.PlansRevision,
                work.Source.Document.Task.Revision, work.Source.Document.Task.OwnerTaskId), deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        { Close(work, _stopping.IsCancellationRequested ? "scheduled_provider_cancelled" : "scheduled_provider_deadline"); return null; }
        catch (InvalidOperationException error) when (error.Message is "scheduled_provider_revoked" or "scheduled_provider_unavailable")
        { Close(work, "scheduled_provider_revoked"); return null; }
        // lint-allow: LLM_NO_SILENT_CATCH - provider faults enter the normal completion path without a business result
        catch { return null; }
    }

    private async Task CollectReturnedAsync()
    {
        KeyValuePair<Guid, Task<ScheduledBusinessResult?>>[] finished;
        lock (_gate) finished = _tasks.Where(pair => pair.Value.IsCompleted).ToArray();
        foreach (var pair in finished)
        {
            AcceptedProviderInvocation work; lock (_gate) work = _held[pair.Key];
            ScheduledBusinessResult? result = null;
            try { result = await pair.Value.ConfigureAwait(false); }
            // lint-allow: LLM_NO_SILENT_CATCH - finalize faulted dispatches without a business result and release the invocation
            catch { }
            Finish(work, result);
            lock (_gate) _tasks.Remove(pair.Key);
        }
    }

    private void Finish(AcceptedProviderInvocation work, ScheduledBusinessResult? result)
    {
        var state = _publication.Complete(work, result);
        if (state.Result is null) throw ScheduledProviderCodec.Invalid();
        lock (_gate) _held.Remove(work.Source.Document.OperationId);
        work.Activity.Dispose(); work.Cancellation.Dispose();
    }

    private void Close(AcceptedProviderInvocation work, string reason)
    {
        _publication.Close(work, reason);
        work.Cancellation.Cancel();
    }
}

[SupportedOSPlatform("windows")]
internal sealed class PreparedScheduledCallback(ScheduledProviderDispatch owner, ExtensionScope scope,
    AcceptedProviderInvocation actual, PlannedScheduledInvocation context, ScheduledPlannedInvocation wire) : IInstalledWork
{
    internal ScheduledPlannedInvocation Invocation => wire;
    public AcceptedExecutionRun Activity => actual.Activity;
    public Guid OperationId => actual.Source.Document.OperationId;
    public FrozenScheduledInvocation FrozenInvocation => context.Invocation;
    public Guid TaskId => actual.Source.Document.ManualTask?.TaskId ?? context.Invocation.SubjectId;
    public string ProviderId => actual.Entry.ProviderId;
    public long TaskRevision => context.TaskRevision;
    public DateOnly LocalDate => actual.Source.Document.HostLocalDate;
    public string TimeZoneId => actual.Source.Document.HostTimeZoneId;
    public string RequireIdentity() { RequireCurrent(); return actual.Entry.RequireIdentity(); }
    public Core.Secrets.SecretValue ProjectIdentity(string field, Core.Secrets.SecretValue material)
    { RequireCurrent(); return actual.Entry.ProjectIdentity(field, material); }
    public bool CanRotateIdentity(string field, Core.Secrets.SecretValue before, Core.Secrets.SecretValue after)
    { RequireCurrent(); return actual.Entry.CanRotateIdentity(field, before, after); }
    public void RequireCurrent()
    {
        var current = owner.RequireActual(context.Invocation, scope.Activation.ExtensionId, actualScope: scope, providerId: null);
        if (!ReferenceEquals(current, actual)) throw new UnauthorizedAccessException("scheduled_invocation_not_active");
        owner.AssertAllowed(context, scope.Activation.ExtensionId, actual.Entry.ProviderId);
    }

    internal ResourceOperationLease AcquireRoot()
    {
        RequireCurrent();
        var root = owner.AcquireCallbackRoot(actual);
        try { RequireCurrent(); return root; }
        catch { root.Dispose(); throw; }
    }
}

internal sealed class WorkNotificationOrigin(BlobReference reference, FrozenScheduledInvocation invocation,
    AcceptedExecutionRun activity, ExecutionTimeBudget budget, ResourceLeaseManager resources, ImmutableArray<ResourceClaim> claims,
    string admissionFailure, Action<SqliteConnection, SqliteTransaction> requireCurrent)
{
    internal BlobReference Reference => reference;
    internal Guid OperationId => invocation.OccurrenceId;
    internal AcceptedExecutionRun Activity => activity;
    internal long ReadConsumedMilliseconds() => budget.Read().ConsumedMilliseconds;

    internal T Use<T>(Func<T> action)
    {
        using var root = resources.TryContinueRun(activity, invocation.NotificationOperationId, claims).Lease ??
            throw new IOException(admissionFailure);
        using var held = root.Borrow(resources, invocation.NotificationOperationId, claims);
        return held.Use(action);
    }

    internal void RequireCurrent(SqliteConnection connection, SqliteTransaction transaction) => requireCurrent(connection, transaction);
}

internal interface IWorkNotificationPorts
{
    NotificationSubmissionPort CreateScheduled(ExtensionManifest manifest, ExtensionScope scope, Func<CoreSubmission, WorkNotificationOrigin> bind);
    NotificationSubmissionPort CreateManual(ExtensionManifest manifest, ExtensionScope scope, Func<CoreSubmission, WorkNotificationOrigin> bind);
}
