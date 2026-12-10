using System.Runtime.Versioning;
using NexusPipeline.Core.Media;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Core.Records;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
public sealed class ExecutionLiveMedia
{
    private readonly object _gate = new();
    private readonly Guid _instanceId;
    private readonly Dictionary<RunMediaContext, Step> _steps = [];
    private readonly Dictionary<Guid, Grant> _grants = [];

    public ExecutionLiveMedia(Guid instanceId)
    {
        if (instanceId == Guid.Empty) throw new ArgumentException("media_instance_required");
        _instanceId = instanceId;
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

    public ExecutionLivePreview OpenPreview(string serverSubject, RunMediaContext context)
    {
        Step step;
        var opening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (!_steps.TryGetValue(context, out step!) || step.Closing || step.Subject != serverSubject) throw Denied();
            step.Active.Add(opening.Task);
        }
        try
        {
            step.RequireLive();
            lock (_gate)
            {
                if (step.Closing) throw Denied();
                if (_grants.Count >= 128) throw new PreviewUnavailableException(PreviewAvailability.Unavailable);
                var grant = new Grant(step);
                _grants.Add(grant.Id, grant);
                return new(this, grant);
            }
        }
        finally { lock (_gate) Complete(step, opening); }
    }

    internal async ValueTask<PreviewImage> CaptureAsync(Grant grant, CancellationToken cancellationToken)
    {
        var capture = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            RequireCurrent(grant);
            if (grant.Capture is not null) throw new InvalidOperationException("media_capture_in_progress");
            grant.Capture = capture.Task;
            grant.Step.Active.Add(capture.Task);
        }
        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, grant.Stopping.Token);
            linked.Token.ThrowIfCancellationRequested();
            grant.Step.RequireLive();
            PreviewImage frame;
            try { frame = await grant.Step.Capture(linked.Token).ConfigureAwait(false); }
            catch (PreviewUnavailableException)
            {
                RequireLive(grant, linked.Token);
                throw;
            }
            RequireLive(grant, linked.Token);
            if (frame.Height > 360 || frame.SizeBytes > ExecutionCaptureInputs.MaximumPngBytes)
                throw new PreviewUnavailableException(PreviewAvailability.Unavailable);
            return frame;
        }
        finally
        {
            lock (_gate)
            {
                grant.Capture = null;
                Complete(grant.Step, capture);
            }
        }
    }

    private static void Complete(Step step, TaskCompletionSource work)
    {
        step.Active.Remove(work.Task);
        work.TrySetResult();
    }

    private void RequireLive(Grant grant, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        grant.Step.RequireLive();
        lock (_gate) RequireCurrent(grant);
    }

    private static void RequireCurrent(Grant grant)
    {
        if (grant.Closing || grant.Step.Closing) throw Denied();
    }

    internal bool IsClosed(Grant grant)
    {
        lock (_gate) return grant.Closing || grant.Step.Closing;
    }

    internal async ValueTask CloseAsync(Grant grant)
    {
        bool cancel;
        Task? active;
        lock (_gate)
        {
            cancel = !grant.Closing;
            grant.Closing = true;
            active = grant.Capture;
            _grants.Remove(grant.Id);
        }
        if (cancel)
        {
            try { grant.Stopping.Cancel(); }
            finally { grant.Canceled.TrySetResult(); }
        }
        await grant.Canceled.Task.ConfigureAwait(false);
        if (active is not null) await active.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
        lock (_gate)
        {
            if (grant.Disposed) return;
            grant.Disposed = true;
            grant.Stopping.Dispose();
        }
    }

    private async Task CloseStepAsync(Step step, TimeSpan timeout)
    {
        Grant[] grants;
        Task[] active;
        lock (_gate)
        {
            step.Closing = true;
            grants = _grants.Values.Where(grant => ReferenceEquals(grant.Step, step)).ToArray();
            active = step.Active.ToArray();
        }
        await Task.WhenAll(grants.Select(grant => CloseAsync(grant).AsTask()).Concat(active))
            .WaitAsync(timeout).ConfigureAwait(false);
        lock (_gate)
        {
            if (_steps.TryGetValue(step.Context, out var current) && ReferenceEquals(step, current)) _steps.Remove(step.Context);
        }
    }

    internal sealed class Step(ExecutionLiveMedia owner, string subject, RunMediaContext context,
        Action requireLive, Func<CancellationToken, ValueTask<PreviewImage>> capture, string? source) : IAsyncDisposable
    {
        internal string Subject { get; } = subject;
        internal string? Source { get; } = source;
        internal RunMediaContext Context { get; } = context;
        internal Action RequireLive { get; } = requireLive;
        internal Func<CancellationToken, ValueTask<PreviewImage>> Capture { get; } = capture;
        internal readonly HashSet<Task> Active = [];
        internal bool Closing;
        internal Task CloseAsync(TimeSpan timeout) => owner.CloseStepAsync(this, timeout);
        public ValueTask DisposeAsync() => new(CloseAsync(TimeSpan.FromSeconds(15)));
    }

    internal sealed class Grant(Step step)
    {
        internal readonly Guid Id = Guid.NewGuid();
        internal readonly Step Step = step;
        internal readonly CancellationTokenSource Stopping = new();
        internal readonly TaskCompletionSource Canceled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Task? Capture;
        internal bool Closing, Disposed;
    }

    private static UnauthorizedAccessException Denied() => new("run_media_grant_required");
}

[SupportedOSPlatform("windows")]
public sealed class ExecutionLivePreview : IAsyncDisposable
{
    private readonly ExecutionLiveMedia _owner;
    private readonly ExecutionLiveMedia.Grant _grant;
    internal ExecutionLivePreview(ExecutionLiveMedia owner, ExecutionLiveMedia.Grant grant) { _owner = owner; _grant = grant; }
    public Guid PreviewId => _grant.Id;
    public string? Source => _grant.Step.Source;
    public bool IsClosed => _owner.IsClosed(_grant);
    internal Task Closed => _grant.Canceled.Task;
    public ValueTask<PreviewImage> CaptureAsync(CancellationToken cancellationToken) => _owner.CaptureAsync(_grant, cancellationToken);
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
