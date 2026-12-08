using System.Collections.Concurrent;
using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

public sealed class ExecutionQueueService
{
    private readonly object _gate = new();
    private readonly List<AcceptedExecutionAdmission> _pending = [];
    private readonly HashSet<Guid> _reserved = [];
    private readonly Dictionary<Guid, ExecutionProgress> _active = [];
    private readonly List<AttemptRuntimeSession> _blockedSessions = [];
    private readonly ChangeSignal _available = new();
    private readonly ChangeSignal _space = new();
    private readonly ChangeSignal _progress = new();
    private ResourceLeaseManager? _resources;
    private RecoveryIndex? _index;
    private RuntimeInstance? _instance;
    private string? _failure;
    private long _revision;
    private bool _consuming, _reconciliationRequired;
    private int _isolated;

    internal AdmissionCommitQueue Commits { get; } = new();
    internal event Action? ProgressChanged;
    internal int Capacity { get; }
    public int PendingCount { get { lock (_gate) return _pending.Count; } }
    public long ProgressRevision => Interlocked.Read(ref _revision);
    public string? FailureCode => Volatile.Read(ref _failure);
    public int PendingReconciliationCount
    {
        get { lock (_gate) return (_reconciliationRequired ? Math.Max(_blockedSessions.Count, 1) : 0) + _isolated; }
    }
    internal bool RequiresGlobalReconciliation { get { lock (_gate) return _reconciliationRequired; } }

    public ExecutionQueueService() : this(64) { }

    internal ExecutionQueueService(int capacity)
    {
        if (capacity is < 1 or > 64) throw new ArgumentOutOfRangeException(nameof(capacity));
        Capacity = capacity;
    }

    internal void Bind(RuntimeInstance instance, ResourceLeaseManager resources, RecoveryIndex index)
    {
        lock (_gate)
        {
            if (_instance is not null && (!ReferenceEquals(_resources, resources) || !ReferenceEquals(_index, index) ||
                _instance.InstanceId != instance.InstanceId || !StringComparer.OrdinalIgnoreCase.Equals(_instance.RuntimeRoot, instance.RuntimeRoot)))
                throw new IOException("execution_admission_inbox_unbound");
            _resources = resources;
            _index = index;
            _instance = instance;
        }
    }

    internal IDisposable Reserve(Guid operationId)
    {
        lock (_gate)
        {
            if (_pending.Any(run => run.Identity.OperationId == operationId) || _reserved.Contains(operationId))
                throw new IOException("execution_admission_already_owned");
            if (_pending.Count + _reserved.Count >= Capacity)
                throw new ExecutionSelectionException("execution_admission_inbox_full") { AdmissionAvailable = _space.Observe() };
            _reserved.Add(operationId);
            return new Reservation(this, operationId);
        }
    }

    internal void Publish(OperationIdentity identity, PreparedExecutionAdmission plan, ResourceOperationLease resources,
        AttemptAcceptanceResult receipt)
    {
        plan.RequireLive();
        if (plan.Identity != identity || receipt.Acceptance.OperationId != identity.OperationId || !receipt.Acceptance.IsNew ||
            plan.Attempt.Plan.ReadWire().JournalId != receipt.JournalId.ToString("D") || plan.Attempt.Reference != receipt.Plan)
            throw new IOException("execution_admission_handoff_unbound");
        lock (_gate)
        {
            if (!_reserved.Remove(identity.OperationId)) throw new IOException("execution_admission_handoff_unreserved");
            _pending.Add(new(identity, plan, resources, receipt));
            _available.Pulse();
        }
    }

    internal AcceptedExecutionAdmission? Take(Guid operationId)
    {
        lock (_gate) return TakeAt(_pending.FindIndex(run => run.Identity.OperationId == operationId));
    }

    internal AcceptedExecutionAdmission? TakeNext()
    {
        lock (_gate) return _pending.Count == 0 ? null : TakeAt(0);
    }

    internal async Task<AcceptedExecutionAdmission> WaitNextAsync(CancellationToken cancellation)
    {
        while (true)
        {
            Task available;
            lock (_gate)
            {
                cancellation.ThrowIfCancellationRequested();
                if (_pending.Count != 0) return TakeAt(0)!;
                available = _available.Observe();
            }
            await available.WaitAsync(cancellation).ConfigureAwait(false);
        }
    }

    private AcceptedExecutionAdmission? TakeAt(int index)
    {
        if (index < 0) return null;
        var run = _pending[index];
        _pending.RemoveAt(index);
        _space.Pulse();
        return run;
    }

    internal void BeginConsumption()
    {
        lock (_gate)
        {
            if (_reconciliationRequired) throw new IOException("execution_runtime_reconciliation_required");
            if (_consuming) throw new IOException("execution_runtime_consumer_already_active");
            _consuming = true;
        }
    }

    internal void EndConsumption() { lock (_gate) _consuming = false; }

    internal ExecutionProgress Track(AcceptedExecutionAdmission admission)
    {
        var progress = new ExecutionProgress(admission, PublishProgress);
        lock (_gate) _active.Add(admission.Identity.OperationId, progress);
        PublishProgress();
        return progress;
    }

    internal void Complete(Guid operationId)
    {
        lock (_gate) _active.Remove(operationId);
        PublishProgress();
    }

    [SupportedOSPlatform("windows")]
    internal void Fail(AttemptRuntimeSession? session, ExecutionProgress progress)
    {
        var isolated = session?.IsDurablyIsolated == true;
        var terminal = session?.IsTerminal == true;
        lock (_gate)
        {
            if (isolated) _isolated++;
            else if (!terminal)
            {
                _reconciliationRequired = true;
                if (session is not null) _blockedSessions.Add(session);
            }
            Volatile.Write(ref _failure, terminal || isolated
                ? "execution_runtime_attempt_failed" : "execution_runtime_reconciliation_required");
        }
        if (isolated || !terminal) progress.Phase("reconciliationRequired");
        if (!isolated && !terminal) _index!.BlockUnknown("execution_runtime_reconciliation_required");
    }

    private void PublishProgress()
    {
        Interlocked.Increment(ref _revision);
        _progress.Pulse();
        ProgressChanged?.Invoke();
    }

    public Task WaitForProgressAsync(long revision, CancellationToken cancellation)
    {
        var changed = _progress.Observe();
        return revision != ProgressRevision ? Task.CompletedTask : changed.WaitAsync(cancellation);
    }

    public IReadOnlyList<ExecutionRunView> ReadActive(string subject)
    {
        lock (_gate) return _active.Values.Select(progress => progress.Read(subject)).ToArray();
    }

    internal void ObserveCancellation(Guid operationId, Guid runId, Guid attemptId)
    {
        ExecutionProgress? progress;
        lock (_gate) progress = _active.GetValueOrDefault(operationId);
        progress?.CancelAccepted(runId, attemptId);
    }

    private sealed class Reservation(ExecutionQueueService owner, Guid operationId) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
                if (owner._reserved.Remove(operationId)) owner._space.Pulse();
        }
    }
}

internal sealed class AcceptedExecutionAdmission(OperationIdentity identity, PreparedExecutionAdmission prepared,
    ResourceOperationLease root, AttemptAcceptanceResult receipt) : IDisposable
{
    internal OperationIdentity Identity { get; } = identity;
    internal PreparedExecutionAdmission Prepared { get; } = prepared;
    internal ResourceOperationLease Root { get; } = root;
    internal AttemptAcceptanceResult Receipt { get; } = receipt;
    public void Dispose() { Prepared.Dispose(); Root.Dispose(); }
}

internal sealed class AdmissionCommitQueue
{
    private sealed record Work(Func<IExecutionAdmissionReceipt> Commit, TaskCompletionSource<IExecutionAdmissionReceipt> Completion);
    private readonly ConcurrentQueue<Work> _pending = new();
    private int _count;
    private int _draining;

    internal IExecutionAdmissionReceipt Run(Func<IExecutionAdmissionReceipt> commit)
    {
        if (Interlocked.Increment(ref _count) > 64)
        {
            Interlocked.Decrement(ref _count);
            throw new ExecutionSelectionException("execution_admission_queue_full");
        }
        var completion = new TaskCompletionSource<IExecutionAdmissionReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending.Enqueue(new(commit, completion));
        if (Interlocked.CompareExchange(ref _draining, 1, 0) == 0) _ = Task.Run(Drain);
        return completion.Task.GetAwaiter().GetResult();
    }

    private void Drain()
    {
        while (true)
        {
            while (_pending.TryDequeue(out var work))
            {
                try { work.Completion.SetResult(work.Commit()); }
                catch (Exception error) { work.Completion.SetException(error); }
                finally { Interlocked.Decrement(ref _count); }
            }
            Volatile.Write(ref _draining, 0);
            if (_pending.IsEmpty || Interlocked.CompareExchange(ref _draining, 1, 0) != 0) return;
        }
    }
}
