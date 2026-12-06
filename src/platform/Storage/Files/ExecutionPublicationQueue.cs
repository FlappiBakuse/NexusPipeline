namespace NexusPipeline.Platform.Storage;

internal sealed class ExecutionPublicationQueue
{
    private sealed record Work(Action<ExecutionContext> Run);
    private readonly object _gate = new();
    private readonly Queue<Work> _pending = new();
    private int _count;
    private int _executingThread;
    private readonly AutoResetEvent _available = new(false);
    private Thread? _worker;
    private bool _closed;
    private Action? _release;
    private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? _nextPublication;
    internal int PendingCount { get { lock (_gate) return _count; } }
    internal Task Released => _released.Task;

    internal Task WaitForNextEnqueue()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            return (_nextPublication ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
        }
    }

    internal void RequireNotReentrant()
    {
        if (Volatile.Read(ref _executingThread) == Environment.CurrentManagedThreadId)
            throw new IOException("execution_publication_reentrancy");
    }

    internal T Run<T>(Func<T> callback) => Run(callback, CancellationToken.None);

    internal T Run<T>(Func<T> callback, CancellationToken cancellation)
    {
        RequireNotReentrant();
        cancellation.ThrowIfCancellationRequested();
        var context = ExecutionContext.Capture();
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var claimed = 0;
        using var registration = cancellation.CanBeCanceled ? cancellation.UnsafeRegister(_ =>
        {
            if (Interlocked.Exchange(ref claimed, 1) == 0) completion.SetCanceled(cancellation);
        }, null) : default;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            cancellation.ThrowIfCancellationRequested();
            if (_count == 64) throw new IOException("execution_publication_capacity_exceeded");
            _count++;
            _pending.Enqueue(new(neutral =>
            {
                // A caller may leave while queued. A callback that started owns its result and cleanup.
                if (cancellation.CanBeCanceled && Interlocked.Exchange(ref claimed, 1) != 0) return;
                try
                {
                    T result = default!;
                    ExecutionContext.Run(context ?? neutral, _ => result = callback(), null);
                    completion.SetResult(result);
                }
                catch (Exception error) { completion.SetException(error); }
            }));
            if (_worker is null)
            {
                // Publishers synchronously wait for this owner, so its worker must not wait for thread-pool injection.
                _worker = new Thread(Drain) { IsBackground = true, Name = "NexusPublication" };
                try
                {
                    if (ExecutionContext.IsFlowSuppressed()) _worker.Start();
                    else { using (ExecutionContext.SuppressFlow()) _worker.Start(); }
                }
                catch { _worker = null; _pending.Dequeue(); _count--; throw; }
            }
            _available.Set();
            _nextPublication?.SetResult();
            _nextPublication = null;
        }
        return completion.Task.GetAwaiter().GetResult();
    }

    internal void Close(Action release)
    {
        Action? immediate = null;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            _nextPublication?.SetException(new ObjectDisposedException(nameof(ExecutionPublicationQueue)));
            _nextPublication = null;
            if (_worker is null) { immediate = release; _available.Dispose(); }
            else
            {
                if (_count == 0) immediate = release; else _release = release;
                _available.Set();
            }
        }
        if (immediate is not null) Release(immediate);
    }

    private void Drain()
    {
        var neutral = ExecutionContext.Capture() ?? throw new InvalidOperationException("publication_context_unavailable");
        while (true)
        {
            Work? work; Action? release = null; var ending = false;
            lock (_gate)
            {
                if (!_pending.TryDequeue(out work) && _closed)
                {
                    ending = true; release = _release; _release = null; _available.Dispose();
                }
            }
            if (work is null)
            {
                if (ending) { if (release is not null) Release(release); return; }
                _available.WaitOne(); continue;
            }
            Volatile.Write(ref _executingThread, Environment.CurrentManagedThreadId);
            try { work.Run(neutral); }
            finally
            {
                Volatile.Write(ref _executingThread, 0);
                lock (_gate) _count--;
            }
        }
    }

    private void Release(Action release)
    {
        try { release(); _released.SetResult(); }
        catch (Exception error) { _released.SetException(error); }
    }
}

internal sealed class ChangeSignal
{
    private TaskCompletionSource? _pending;

    internal Task Observe()
    {
        if (Volatile.Read(ref _pending) is { } pending) return pending.Task;
        var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return (Interlocked.CompareExchange(ref _pending, created, null) ?? created).Task;
    }

    internal void Pulse() => Interlocked.Exchange(ref _pending, null)?.TrySetResult();

    internal static async Task WaitAsync(Task changed, DateTimeOffset? due, TimeProvider clock, CancellationToken stopping)
    {
        if (due is null)
        {
            await changed.WaitAsync(stopping).ConfigureAwait(false);
            return;
        }
        var remaining = due.Value - clock.GetUtcNow();
        if (remaining <= TimeSpan.Zero) return;
        // Managed timers have a finite maximum interval.
        var interval = TimeSpan.FromMilliseconds(Math.Ceiling(Math.Min(remaining.TotalMilliseconds, TimeSpan.FromDays(30).TotalMilliseconds)));
        try { await changed.WaitAsync(interval, clock, stopping).ConfigureAwait(false); }
        catch (TimeoutException) { }
    }

    internal static async Task WaitForAnyAsync(IEnumerable<Task> changes, DateTimeOffset? due, TimeProvider clock, CancellationToken stopping)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        try
        {
            var changed = Task.WhenAny(changes.Select(change => change.WaitAsync(wait.Token)));
            await WaitAsync(changed, due, clock, stopping).ConfigureAwait(false);
        }
        finally { await wait.CancelAsync().ConfigureAwait(false); }
    }

}
