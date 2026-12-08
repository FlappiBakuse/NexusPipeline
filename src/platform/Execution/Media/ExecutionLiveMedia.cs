using System.Runtime.Versioning;
using NexusPipeline.Core.Media;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Core.Records;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
public sealed class ExecutionLiveMedia : IRunMediaAuthorization, IMediaFrameSource
{
    [ThreadStatic] private static Grant? _opening;
    private readonly object _gate = new();
    private readonly Guid _instanceId;
    private readonly Dictionary<RunMediaContext, Step> _steps = [];
    private readonly Dictionary<Guid, Grant> _grants = [];
    private readonly HashSet<Grant> _pendingOpens = [];
    public MediaPreviewRegistry Previews { get; }

    public ExecutionLiveMedia(Guid instanceId)
    {
        if (instanceId == Guid.Empty) throw new ArgumentException("media_instance_required");
        _instanceId = instanceId; Previews = new(this);
    }

    internal Step Register(string subject, RunMediaContext context, Action requireLive,
        Func<CancellationToken, ValueTask<PreviewImage>> capture, string? source)
    {
        if (context.InstanceId != _instanceId || string.IsNullOrWhiteSpace(subject)) throw Denied();
        ArgumentNullException.ThrowIfNull(requireLive);
        ArgumentNullException.ThrowIfNull(capture);
        lock (_gate)
        {
            if (source is not (null or "pc_game" or "emulator")) throw Denied();
            var step = new Step(this, subject, context, requireLive, capture, source);
            if (_steps.Count >= 32 || !_steps.TryAdd(context, step)) throw Denied();
            return step;
        }
    }

    public ExecutionLivePreview OpenPreview(string serverSubject, RunMediaContext context, string extensionId, string providerId)
    {
        Grant grant;
        TaskCompletionSource task;
        lock (_gate)
        {
            if (!_steps.TryGetValue(context, out var step) || step.Closing || step.Subject != serverSubject ||
                _grants.Count + _pendingOpens.Count >= 128)
                throw Denied();
            grant = new Grant(step, extensionId);
            _pendingOpens.Add(grant);
            task = Track(grant);
        }
        var previous = _opening;
        MediaPreview? preview = null;
        try
        {
            grant.Step.RequireLive();
            lock (_gate) RequirePending(grant);
            // Core authorizes synchronously during Open. Only this call can use its pending grant.
            _opening = grant;
            preview = Previews.Open(context, extensionId, providerId);
            lock (_gate)
            {
                RequirePending(grant);
                grant.Preview = preview;
                _grants.Add(preview.PreviewId, grant);
                _pendingOpens.Remove(grant);
            }
            return new(this, grant);
        }
        finally
        {
            _opening = previous;
            bool abandoned;
            lock (_gate) abandoned = _pendingOpens.Remove(grant);
            try
            {
                if (abandoned)
                {
                    try { preview?.Dispose(); }
                    finally { grant.Stopping.Dispose(); }
                }
            }
            finally { Leave(grant, task); }
        }
    }

    public void AssertAllowed(RunMediaContext context, string extensionId)
    {
        Step step;
        TaskCompletionSource task;
        lock (_gate)
        {
            step = RequireAllowedStep(context, extensionId);
            task = Track(step);
        }
        try
        {
            step.RequireLive();
            lock (_gate)
                if (!ReferenceEquals(step, RequireAllowedStep(context, extensionId))) throw Denied();
        }
        finally { lock (_gate) Complete(step, task); }
    }

    private Step RequireAllowedStep(RunMediaContext context, string extensionId)
    {
        if (!_steps.TryGetValue(context, out var step) || step.Closing) throw Denied();
        // Core authorizes the step and extension. A different open grant can still authorize that pair.
        if (_opening is { } pending && ReferenceEquals(pending.Step, step) &&
            pending.ExtensionId == extensionId && _pendingOpens.Contains(pending)) return step;
        if (_grants.Values.Any(grant => ReferenceEquals(grant.Step, step) && grant.ExtensionId == extensionId && !grant.Closed))
            return step;
        throw Denied();
    }

    public ValueTask<PreviewImage> CaptureAsync(MediaCaptureRequest request, CancellationToken cancellationToken)
    {
        Grant grant;
        TaskCompletionSource task;
        lock (_gate)
        {
            if (!_grants.TryGetValue(request.PreviewId, out grant!) || grant.Step.Context != request.Context || grant.ExtensionId != request.ExtensionId ||
                request.RequestId == Guid.Empty || request.Sequence > 9007199254740991) throw Denied();
            RequireCurrent(grant);
            RequireSequence(grant, request.Sequence);
            task = Track(grant);
        }
        try
        {
            grant.Step.RequireLive();
            lock (_gate)
            {
                RequireCurrent(grant);
                RequireSequence(grant, request.Sequence);
                grant.Sequence = request.Sequence;
                grant.SourceBusy = true;
            }
        }
        catch { Leave(grant, task); throw; }
        return CaptureGrantedAsync(grant, task, cancellationToken, source: true);
    }

    internal ValueTask<PreviewImage> CapturePreviewAsync(Grant grant, CancellationToken cancellation) =>
        CaptureGrantedAsync(grant, Enter(grant), cancellation, source: false);

    private async ValueTask<PreviewImage> CaptureGrantedAsync(Grant grant, TaskCompletionSource task,
        CancellationToken cancellation, bool source)
    {
        try
        {
            RequireLive(grant);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, grant.Step.Stopping.Token, grant.Stopping.Token);
            var frame = source ? await grant.Step.Capture(linked.Token).ConfigureAwait(false) :
                await grant.Preview!.CaptureAsync(linked.Token).ConfigureAwait(false);
            linked.Token.ThrowIfCancellationRequested();
            RequireLive(grant);
            return frame;
        }
        finally
        {
            if (source) lock (_gate) grant.SourceBusy = false;
            Leave(grant, task);
        }
    }

    private TaskCompletionSource Enter(Grant grant)
    {
        lock (_gate)
        {
            RequireCurrent(grant);
            return Track(grant);
        }
    }

    private static TaskCompletionSource Track(Grant grant)
    {
        var task = Track(grant.Step);
        grant.Active.Add(task);
        return task;
    }

    private static TaskCompletionSource Track(Step step)
    {
        var task = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        step.Active.Add(task);
        return task;
    }

    private void Leave(Grant grant, TaskCompletionSource task)
    {
        lock (_gate)
        {
            grant.Active.Remove(task);
            Complete(grant.Step, task);
        }
    }

    private static void Complete(Step step, TaskCompletionSource task)
    {
        step.Active.Remove(task);
        task.TrySetResult();
    }

    private void RequireLive(Grant grant)
    {
        lock (_gate) RequireCurrent(grant);
        grant.Step.RequireLive();
        lock (_gate) RequireCurrent(grant);
    }

    private void RequirePending(Grant grant)
    {
        RequireStep(grant);
        if (!_pendingOpens.Contains(grant)) throw Denied();
    }

    private void RequireStep(Grant grant)
    {
        if (grant.Closed || grant.Step.Closing || !_steps.TryGetValue(grant.Step.Context, out var step) ||
            !ReferenceEquals(step, grant.Step)) throw Denied();
    }

    private void RequireCurrent(Grant grant)
    {
        RequireStep(grant);
        if (ReferenceEquals(_opening, grant) && _pendingOpens.Contains(grant)) return;
        if (grant.Preview is null ||
            !_grants.TryGetValue(grant.Preview.PreviewId, out var current) || !ReferenceEquals(current, grant)) throw Denied();
    }

    private static void RequireSequence(Grant grant, long sequence)
    {
        if (sequence <= grant.Sequence || grant.SourceBusy) throw Denied();
    }

    internal async ValueTask CloseAsync(Grant grant)
    {
        Close(grant);
        await grant.ClosedSignal.Task.ConfigureAwait(false);
        Task[] pending;
        lock (_gate) pending = grant.Active.Select(task => task.Task).ToArray();
        await Task.WhenAll(pending).WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        ReleaseStopping(grant);
    }

    private void ReleaseStopping(Grant grant)
    { lock (_gate) { if (grant.StoppingDisposed) return; grant.StoppingDisposed = true; grant.Stopping.Dispose(); } }

    private void Close(Grant grant)
    {
        lock (_gate)
        {
            if (grant.Closed) return;
            grant.Closed = true;
            if (grant.Preview is { } preview) _grants.Remove(preview.PreviewId);
        }
        try { grant.Stopping.Cancel(); }
        finally
        {
            try { grant.Preview?.Dispose(); }
            finally { grant.ClosedSignal.TrySetResult(); }
        }
    }

    private async Task CloseStepAsync(Step step, TimeSpan timeout)
    {
        Grant[] grants;
        lock (_gate)
        {
            if (step.Closed) return;
            step.Closing = true;
            grants = _grants.Values.Where(grant => ReferenceEquals(grant.Step, step)).ToArray();
        }
        step.Stopping.Cancel();
        foreach (var grant in grants) Close(grant);
        await Task.WhenAll(grants.Select(grant => grant.ClosedSignal.Task)).ConfigureAwait(false);
        Task[] active;
        lock (_gate) active = step.Active.Select(task => task.Task).ToArray();
        await Task.WhenAll(active).WaitAsync(timeout).ConfigureAwait(false);
        lock (_gate)
        {
            if (step.Active.Count != 0) throw new IOException("media_step_collection_pending");
            if (_steps.TryGetValue(step.Context, out var current) && ReferenceEquals(step, current)) _steps.Remove(step.Context);
            step.Closed = true;
        }
        foreach (var grant in grants) ReleaseStopping(grant);
        step.Stopping.Dispose();
    }

    internal sealed class Step(ExecutionLiveMedia owner, string subject, RunMediaContext context,
        Action requireLive, Func<CancellationToken, ValueTask<PreviewImage>> capture, string? source) : IAsyncDisposable
    {
        internal string Subject { get; } = subject;
        internal string? Source { get; } = source;
        internal RunMediaContext Context { get; } = context;
        internal Action RequireLive { get; } = requireLive;
        internal Func<CancellationToken, ValueTask<PreviewImage>> Capture { get; } = capture;
        internal readonly HashSet<TaskCompletionSource> Active = [];
        internal readonly CancellationTokenSource Stopping = new();
        internal bool Closing, Closed;
        internal Task CloseAsync(TimeSpan timeout) => owner.CloseStepAsync(this, timeout);
        public ValueTask DisposeAsync() => new(CloseAsync(TimeSpan.FromSeconds(15)));
    }

    internal sealed class Grant(Step step, string extensionId)
    {
        internal readonly Step Step = step;
        internal readonly HashSet<TaskCompletionSource> Active = [];
        internal readonly TaskCompletionSource ClosedSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool StoppingDisposed;
        internal readonly string ExtensionId = extensionId;
        internal readonly CancellationTokenSource Stopping = new();
        internal MediaPreview? Preview;
        internal long Sequence;
        internal bool SourceBusy, Closed;
    }

    private static UnauthorizedAccessException Denied() => new("run_media_grant_required");
}

[SupportedOSPlatform("windows")]
public sealed class ExecutionLivePreview : IAsyncDisposable
{
    private readonly ExecutionLiveMedia _owner;
    private readonly ExecutionLiveMedia.Grant _grant;
    internal ExecutionLivePreview(ExecutionLiveMedia owner, ExecutionLiveMedia.Grant grant) { _owner = owner; _grant = grant; }
    public Guid PreviewId => _grant.Preview!.PreviewId;
    public string? Source => _grant.Step.Source;
    public ValueTask<PreviewImage> CaptureAsync(CancellationToken cancellationToken) => _owner.CapturePreviewAsync(_grant, cancellationToken);
    public ValueTask DisposeAsync() => _owner.CloseAsync(_grant);
}

public sealed class LiveLogReader : ILiveLogReader
{
    private readonly InstanceLease _lease;
    public LiveLogReader(RuntimeInstance instance, InstanceLease lease)
    { lease.VerifyHeld(instance); _lease = lease; }
    public LiveLogTail ReadTail(RunLogKey key, int maximumBytes) => _lease.LiveLogs.ReadTail(key, maximumBytes);
    public LiveLogSubscription Subscribe(RunLogKey key) => _lease.LiveLogs.Subscribe(key);
}

internal sealed class LiveLogHub(InstanceLease lease)
{
    private const int MaximumWriters = 128;
    private readonly object _gate = new();
    private readonly Dictionary<RunLogKey, LiveLogWriter> _writers = [];
    private readonly OrderedDictionary<RunLogKey, LiveLogFeed> _finished = [];
    private int _subscribers;
    private bool _closed;

    internal LiveLogWriter Register(StepEvidenceBinding binding, string role)
    {
        lease.VerifyHeld(lease.Instance);
        if (binding.InstanceId != lease.Instance.InstanceId) throw new IOException("run_log_live_instance_mismatch");
        var logRole = role switch { "process" => RunLogRole.Main, "preHook" => RunLogRole.PreHook,
            "postHook" => RunLogRole.PostHook, _ => throw new IOException("run_log_live_role_invalid") };
        var key = new RunLogKey(binding.RunId, binding.AttemptId, binding.StepId, logRole);
        lock (_gate)
        {
            if (_closed || _writers.Count >= MaximumWriters || _writers.ContainsKey(key))
                throw new IOException("run_log_live_writer_conflict");
            _finished.Remove(key);
            var writer = new LiveLogWriter(new(key), () => Finish(key));
            _writers.Add(key, writer); return writer;
        }
    }

    internal LiveLogTail ReadTail(RunLogKey key, int maximumBytes)
    { lease.VerifyHeld(lease.Instance); return Find(key).ReadTail(maximumBytes); }

    internal LiveLogSubscription Subscribe(RunLogKey key)
    {
        lease.VerifyHeld(lease.Instance);
        var feed = Find(key);
        if (Interlocked.Increment(ref _subscribers) > 64)
        { Interlocked.Decrement(ref _subscribers); throw new IOException("run_log_subscription_limit"); }
        try { return feed.Subscribe(() => Interlocked.Decrement(ref _subscribers)); }
        catch { Interlocked.Decrement(ref _subscribers); throw; }
    }

    private LiveLogFeed Find(RunLogKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        lock (_gate)
        {
            if (_writers.TryGetValue(key, out var writer)) return writer.Feed;
            if (_finished.TryGetValue(key, out var feed)) return feed;
            throw new IOException("run_log_not_active");
        }
    }

    private void Finish(RunLogKey key)
    {
        lock (_gate)
        {
            if (!_writers.Remove(key, out var writer)) return;
            if (_finished.Count == MaximumWriters * 2) _finished.RemoveAt(0);
            _finished.Add(key, writer.Feed);
        }
    }

    internal void Release(Guid runId, Guid attemptId)
    {
        lock (_gate)
            foreach (var key in _finished.Keys.Where(key => key.RunId == runId && key.AttemptId == attemptId).ToArray())
                _finished.Remove(key);
    }

    internal void Close()
    {
        LiveLogWriter[] active;
        lock (_gate) { _closed = true; active = _writers.Values.ToArray(); _writers.Clear(); _finished.Clear(); }
        foreach (var writer in active) writer.Dispose();
    }
}

internal sealed class LiveLogWriter(LiveLogFeed feed, Action release) : IDisposable
{
    internal LiveLogFeed Feed { get; } = feed;
    private int _disposed;
    internal void Write(long offset, Processes.ProcessOutputSource source, ReadOnlySpan<byte> bytes, int? fileId, long? fileOffset) =>
        Feed.Publish(offset, fileId.HasValue ? "file" : source == Processes.ProcessOutputSource.StandardOutput ? "stdout" : "stderr",
            bytes, fileId, fileOffset);
    internal void Complete(bool durableComplete, string? reason) => Feed.Complete(durableComplete, reason);
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Feed.Complete(false, "run_log_writer_stopped"); release();
    }
}
