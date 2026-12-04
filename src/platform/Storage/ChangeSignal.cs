namespace NexusPipeline.Platform.Storage;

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
