using System.Runtime.Versioning;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Execution;

internal enum DebugExecutionSpeed { Instant, Fast, Realistic }
internal enum DebugExecutionOutcome { Seeded, Succeed, Retry, Fail }
internal sealed record DebugExecutionSettings(DebugExecutionSpeed ExecutionSpeed, DebugExecutionOutcome ExecutionOutcome)
{
    internal TimeSpan StepDuration => TimeSpan.FromMilliseconds(ExecutionSpeed switch
    {
        DebugExecutionSpeed.Instant => 1200, DebugExecutionSpeed.Fast => 3000, _ => 8000
    });
}

[SupportedOSPlatform("windows")]
internal sealed class DebugExecutionSimulator : IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, DebugExecutionRun> _runs = [];
    private readonly RuntimeInstance _instance;
    private readonly InstanceLease _lease;
    private readonly ExecutionAdmissionService _admission;
    private readonly ExecutionLiveMedia _media;
    private readonly DebugExecutionOperations _operations;
    private readonly Action<Exception> _reportFailure;
    private readonly int _seed;
    private bool _draining;
    private long _revision;
    private DebugExecutionSettings _settings = new(DebugExecutionSpeed.Fast, DebugExecutionOutcome.Seeded);

    internal DebugExecutionSimulator(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ExecutionAdmissionService admission, ExecutionLiveMedia media, int seed, Action<Exception> reportFailure)
    {
        _instance = instance; _lease = lease; _admission = admission; _media = media; _seed = seed; _reportFailure = reportFailure;
        _operations = new(instance, database);
        _operations.CloseInterrupted();
    }

    internal event Action? Changed;
    internal long Revision => Interlocked.Read(ref _revision);
    internal DebugExecutionSettings Settings { get { lock (_gate) return _settings; } }

    internal DebugExecutionSettings Configure(DebugExecutionSpeed? speed, DebugExecutionOutcome? outcome)
    {
        lock (_gate)
        {
            if (_draining) throw new ExecutionSelectionException("execution_host_unavailable");
            return _settings = new(speed ?? _settings.ExecutionSpeed, outcome ?? _settings.ExecutionOutcome);
        }
    }

    internal IReadOnlyList<ExecutionRunView> Read(string? subject)
    {
        lock (_gate) return _runs.Values.Select(run => run.Read(subject)).ToArray();
    }

    internal ExecutionRunView? Find(Guid runId, Guid attemptId, string subject)
    {
        lock (_gate) return _runs.TryGetValue(runId, out var run) ? run.Find(attemptId, subject) : null;
    }

    internal ExecutionControlAcceptance Start(Guid operationId, string subject, ExecutionSelectionRequest request, DateTimeOffset now)
        => Start(operationId, subject, request, now, null).Result;

    internal IExecutionAdmissionReceipt StartScheduled(PreparedExecutionOrigin origin, DateTimeOffset now)
    {
        var (result, journal) = Start(origin.OperationId, origin.SubjectId, origin.Request, now, origin);
        return new ScheduledReceipt(result.Acceptance, journal);
    }

    private sealed record ScheduledReceipt(OperationAcceptance Acceptance, Guid JournalId) : IExecutionAdmissionReceipt;

    private (ExecutionControlAcceptance Result, Guid JournalId) Start(Guid operationId, string subject,
        ExecutionSelectionRequest request, DateTimeOffset now, PreparedExecutionOrigin? origin)
    {
        var identity = ExecutionStartIdentity.Create(operationId, subject, request);
        lock (_gate)
        {
            if (_operations.Replay(identity) is { } replay) return replay;
            if (_draining) throw new ExecutionSelectionException("execution_host_unavailable");
            if (_runs.Count >= 16) throw new ExecutionSelectionException("execution_host_unavailable")
                { AdmissionAvailable = _runs.Values.First().Work };
            using var draft = _admission.DryRun(request, now);
            if (draft.PlanDigest is null) throw new ExecutionSelectionException(draft.Explanation.ReasonCode);
            var active = _runs.Values.FirstOrDefault(run => run.Overlaps(draft.Explanation));
            if (active is not null) throw new ExecutionSelectionException("execution_resource_conflict") { AdmissionAvailable = active.Work };
            var attempt = new DebugExecutionOperations.Attempt(operationId, origin?.RunId ?? Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1);
            var run = new DebugExecutionRun(_instance, _lease, _media, attempt, subject, draft.Explanation, now,
                origin is not null, Publish, draft.DebugAdapterPlans!);
            (OperationAcceptance Acceptance, string PlanDigest) accepted;
            try { accepted = _operations.Start(identity, request, attempt, now, previousOperation: null, automatic: origin is not null, origin); }
            catch { run.Dispose(); throw; }
            _runs.Add(attempt.RunId, run);
            run.Work = ExecuteAsync(run, _settings, accepted.PlanDigest);
            Publish();
            return (DebugExecutionOperations.Describe(accepted.Acceptance, attempt.RunId, attempt.AttemptId, identity.Kind), attempt.JournalId);
        }
    }

    internal ExecutionControlAcceptance Cancel(Guid operationId, string subject, Guid startOperation, Guid runId, Guid attemptId,
        DateTimeOffset now)
    {
        lock (_gate)
        {
            var run = _runs.GetValueOrDefault(runId);
            var cancellationKind = _operations.ReadCancellationKind(operationId, subject);
            var waiting = cancellationKind is null ? run?.Waiting == true : cancellationKind == ExecutionRetryCancellation.Kind;
            var identity = DebugExecutionOperations.Cancellation(operationId, subject, startOperation, runId, attemptId, waiting);
            if (_operations.Replay(identity) is { } replay) return replay.Result;
            if (run is null || run.Subject != subject || run.Identity.OperationId != startOperation || run.Identity.AttemptId != attemptId)
                throw new OperationConflictException();
            if (!run.CanCancel) throw new IOException("execution_cancel_parent_unavailable");
            var accepted = _operations.Cancel(identity, run.Identity, now);
            run.Cancel();
            return accepted;
        }
    }

    internal async Task DrainAsync()
    {
        Task[] writers;
        lock (_gate)
        {
            _draining = true;
            foreach (var run in _runs.Values.Where(run => run.CanCancel)) run.Cancel();
            writers = _runs.Values.Select(run => run.Work).ToArray();
        }
        await Task.WhenAll(writers).ConfigureAwait(false);
    }

    internal void Resume() { lock (_gate) _draining = false; }

    public ValueTask DisposeAsync() => new(DrainAsync());

    private async Task ExecuteAsync(DebugExecutionRun run, DebugExecutionSettings settings, string planDigest)
    {
        var outcome = settings.ExecutionOutcome switch
        {
            DebugExecutionOutcome.Seeded => (DebugRunDisposition)((uint)(_seed + run.ScriptOrder) % 4),
            DebugExecutionOutcome.Retry => DebugRunDisposition.Retry,
            DebugExecutionOutcome.Fail => DebugRunDisposition.Fail,
            _ => DebugRunDisposition.Succeed
        };
        try
        {
            await run.ExecuteAttemptAsync(settings.StepDuration, outcome, planDigest).ConfigureAwait(false);
            if (outcome == DebugRunDisposition.Retry && run.CanRetry && !run.Stopping.IsCancellationRequested)
                await RetryAsync(run, settings.StepDuration).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (run.Stopping.IsCancellationRequested) { }
        catch (Exception error) { _reportFailure(error); run.Fail(); }
        try
        {
            lock (_gate) run.Seal();
            await run.ClosePreviewAsync().ConfigureAwait(false);
            var summary = run.Summarize(DateTimeOffset.UtcNow);
            var path = RunSummaryArchive.Publish(_instance, summary);
            lock (_gate)
            {
                _operations.Complete(summary, path, run.NotificationRoutes());
                _runs.Remove(run.Identity.RunId);
            }
        }
        catch (Exception error)
        {
            lock (_gate)
            {
                _operations.FailArchive(run.OperationIds);
                _runs.Remove(run.Identity.RunId);
            }
            _reportFailure(error);
        }
        finally
        {
            lock (_gate) { _runs.Remove(run.Identity.RunId); run.Dispose(); }
            Publish();
        }
    }

    private async Task RetryAsync(DebugExecutionRun run, TimeSpan duration)
    {
        lock (_gate)
        {
            run.Stopping.ThrowIfCancellationRequested();
            run.WaitForRetry();
        }
        await Task.Delay(duration, run.Stopping).ConfigureAwait(false);
        await run.ClosePreviewAsync().ConfigureAwait(false);
        string planDigest;
        lock (_gate)
        {
            run.Stopping.ThrowIfCancellationRequested();
            var original = run.Identity;
            var identity = ExecutionStartIdentity.Create(Guid.NewGuid(), run.Subject, run.Selection.Request);
            var next = new DebugExecutionOperations.Attempt(identity.OperationId, original.RunId, Guid.NewGuid(), Guid.NewGuid(), 2);
            var now = DateTimeOffset.UtcNow;
            planDigest = _operations.Start(identity, run.Selection.Request, next, now, original.OperationId, run.Automatic).PlanDigest;
            run.BeginRetry(next, now);
        }
        await run.ExecuteAttemptAsync(duration, DebugRunDisposition.Succeed, planDigest).ConfigureAwait(false);
    }

    private void Publish()
    {
        Interlocked.Increment(ref _revision);
        Changed?.Invoke();
    }
}

internal enum DebugRunDisposition { Succeed, Retry, Fail, Cancel }
