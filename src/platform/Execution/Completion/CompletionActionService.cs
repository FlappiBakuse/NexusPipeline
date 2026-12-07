using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Windows;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
public sealed class CompletionActionService : IAttemptTerminalObserver
{
    internal const string HostSubject = "host:completion";
    private readonly NexusStateDatabase _database;
    private readonly InstanceLease _lease;
    private readonly HostLifecycle _lifecycle;
    private readonly ResourceLeaseManager _resources;
    private readonly RecoveryIndex _recovery;
    private readonly ICompletionLocalAuthorization _authorization;
    private readonly CompletionIntentSource _source;
    private readonly IHostCompletionExit _hostExit;
    private readonly IWindowsCompletionCalls _native;
    private readonly TimeProvider _clock;
    private readonly Dictionary<Guid, CompletionAuthorizationSource> _pending = [];
    private readonly HashSet<Guid> _handled;
    private readonly ChangeSignal _recoveryChanged = new();
    private readonly Channel<byte> _pulse = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly CancellationTokenSource _stopping = new();
    private readonly object _gate = new();
    private HostCompletionDrain? _drain;
    private CompletionActionSnapshot? _current;
    private CancellationTokenSource? _countdown;
    private Task _loop = Task.CompletedTask;
    private int _started;
    private bool _processing;

    public string? FailureCode { get; private set; }
    public Guid? PendingOperationId { get { lock (_gate) return _drain?.OperationId; } }
    internal bool HasQueuedOrRunningPulse => _pulse.Reader.TryPeek(out _) || Volatile.Read(ref _processing);

    public CompletionActionService(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, InstanceLease lease,
        HostLifecycle lifecycle, ResourceLeaseManager resources, RecoveryIndex recovery, ExecutionRunFinality finality,
        ICompletionLocalAuthorization authorization, IHostCompletionExit hostExit, TimeProvider? clock)
        : this(instance, database, contracts, lease, lifecycle, resources, recovery, finality, authorization, hostExit,
            new WindowsCompletionCalls(), clock ?? TimeProvider.System) { }

    internal CompletionActionService(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, InstanceLease lease,
        HostLifecycle lifecycle, ResourceLeaseManager resources, RecoveryIndex recovery, ExecutionRunFinality finality,
        ICompletionLocalAuthorization authorization, IHostCompletionExit hostExit, IWindowsCompletionCalls native, TimeProvider clock)
    {
        lease.VerifyHeld(instance);
        if (!lifecycle.UsesRecoveryIndex(recovery) || !resources.UsesRecoveryIndex(recovery) ||
            database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot)
            throw new IOException("completion_instance_unbound");
        _database = database; _lease = lease; _lifecycle = lifecycle; _resources = resources; _recovery = recovery;
        _source = new(instance, database, contracts, lease, finality);
        _authorization = authorization; _hostExit = hostExit; _native = native; _clock = clock;
        _handled = CompletionActionStartup.Recover(database, lease, recovery);
    }

    public void OnCommitted(AttemptReceipt receipt)
    {
        if (_stopping.IsCancellationRequested || FailureCode is not null) return;
        lock (_gate) if (_handled.Contains(receipt.Facts.RunId)) return;
        try
        {
            _authorization.ObserveTerminal(receipt);
            if (_source.Capture(receipt) is not { } source) return;
            lock (_gate)
            {
                if (_stopping.IsCancellationRequested || !_handled.Add(source.Intent.RunId)) return;
                _pending.Add(source.Intent.RunId, source);
                BeginDrain();
                _pulse.Writer.TryWrite(0);
            }
        }
        catch (Exception error) when (IsStateFailure(error))
        { ReportFailure("completion_registration_failed"); }
    }

    public Task RunAsync()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("completion_already_started");
        return _loop = LoopAsync();
    }

    public CompletionActionSnapshot? Read(Guid operationId)
    {
        lock (_gate)
            return _current?.OperationId == operationId ? _current : CompletionActionStartup.Read(_database, operationId);
    }

    public Task CancelLocalAsync(Guid operationId, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        lock (_gate)
            if (!Cancel(operationId, force: false) && Read(operationId)?.Phase != CompletionEffectPhase.Cancelled)
                throw new InvalidOperationException("completion_not_cancellable");
        return Task.CompletedTask;
    }

    public bool RevokeLocalAuthorization()
    {
        _authorization.Revoke();
        lock (_gate) return _drain is not null && Cancel(_drain.OperationId, force: true);
    }

    public async Task StopAsync()
    {
        _stopping.Cancel();
        await _loop.ConfigureAwait(false);
        lock (_gate) if (_drain is not null) Cancel(_drain.OperationId, force: true);
    }

    private async Task LoopAsync()
    {
        _recovery.Changed += OnRecoveryChanged;
        try
        {
            while (await _pulse.Reader.WaitToReadAsync(_stopping.Token).ConfigureAwait(false))
            {
                Volatile.Write(ref _processing, true);
                while (_pulse.Reader.TryRead(out _)) { }
                await ProcessPendingAsync().ConfigureAwait(false);
                Volatile.Write(ref _processing, false);
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        catch (Exception error) when (IsStateFailure(error)) { ReportFailure("completion_reconciliation_required"); }
        finally
        {
            Volatile.Write(ref _processing, false);
            _recovery.Changed -= OnRecoveryChanged;
        }
    }

    private async Task ProcessPendingAsync()
    {
        while (!_stopping.IsCancellationRequested && FailureCode is null)
        {
            var released = _resources.ObserveRelease();
            var drained = _lifecycle.ObserveWorkRelease();
            var recovery = _recoveryChanged.Observe();
            var ready = TakeReady();
            if (ready is not null)
            {
                await RunCountdownAsync(ready).ConfigureAwait(false);
                continue;
            }
            lock (_gate) if (_pending.Count == 0 || _current is { Phase: CompletionEffectPhase.Accepted or CompletionEffectPhase.Unknown }) return;
            await Task.WhenAny(released, drained, recovery).WaitAsync(_stopping.Token).ConfigureAwait(false);
        }
    }

    private void BeginDrain()
    {
        if (_drain is not null || _pending.Count == 0) return;
        if (_lifecycle.Phase != HostLifecyclePhase.Running) { _pending.Clear(); return; }
        var operationId = Guid.NewGuid();
        using var root = _resources.TryAcquire(operationId,
            [new("scheduling:state", ResourceClaimMode.Mutation), new("automation:definitions", ResourceClaimMode.Reference),
                new("settings:host", ResourceClaimMode.Reference)]).Lease;
        if (root is null) return;
        _ = new StartupQueueStore(_lease.Instance, _database, _lease, _resources, TimeProvider.System).CommitUnderRoot(root);
        _drain = _lifecycle.BeginCompletionDrain(operationId, false, false);
        if (_drain is not null) _current = null;
        else _pending.Clear();
    }

    private Countdown? TakeReady()
    {
        lock (_gate)
        {
            BeginDrain();
            if (_pending.Count == 0 || _drain is not { } drain || !drain.TryReserve()) return null;
            var sources = _pending.Values.OrderBy(item => item.Intent.RunId).ToArray();
            _pending.Clear();
            if (sources.Any(item => item.Intent.Action != sources[0].Intent.Action))
            {
                drain.Dispose(); _drain = null;
                return null;
            }
            var group = CompletionActionPolicy.Combine(sources.Select(item => item.Intent).ToArray());
            var context = CompletionAuthorizationContext.Create(group, sources);
            return new(drain, context, _countdown = CancellationTokenSource.CreateLinkedTokenSource(_stopping.Token));
        }
    }

    private async Task RunCountdownAsync(Countdown countdown)
    {
        var (drain, context, cancellation) = countdown;
        using var lifetime = cancellation;
        try
        {
            if (!await _authorization.RequestApprovalAsync(context, cancellation.Token).ConfigureAwait(false)) return;
            var wait = context.Frozen.Action == AutomationCompletionAction.Exit ? TimeSpan.Zero : TimeSpan.FromSeconds(60);
            var started = _clock.GetTimestamp();
            var now = _clock.GetUtcNow();
            lock (_gate)
            {
                if (_drain != drain || cancellation.IsCancellationRequested) return;
                var snapshot = new CompletionActionSnapshot(drain.OperationId, HostSubject, context.Frozen,
                    CompletionEffectPhase.Countdown, now, now + wait, null);
                CompletionActionStartup.Save(_database, _lease, snapshot, insert: true);
                _current = snapshot;
            }
            var remaining = wait - _clock.GetElapsedTime(started);
            while (remaining > TimeSpan.Zero)
            {
                await Task.Delay(remaining < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : remaining,
                    _clock, cancellation.Token).ConfigureAwait(false);
                remaining = wait - _clock.GetElapsedTime(started);
            }
            await Task.Run(() => Invoke(countdown), CancellationToken.None).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            _authorization.Forget(context);
            lock (_gate)
            {
                if (_drain == drain) Cancel(drain.OperationId, force: true);
                if (_countdown == cancellation) _countdown = null;
            }
        }
    }

    private void Invoke(Countdown countdown)
    {
        var (drain, context, cancellation) = countdown;
        var entered = false;
        CompletionNativeResult result;
        try
        {
            result = _authorization.UseApproved(context, () =>
            {
                lock (_gate)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    if (_drain != drain || _current?.Phase != CompletionEffectPhase.Countdown) throw new IOException("completion_countdown_unbound");
                    if (!drain.TryEnterEffect()) throw new IOException("completion_recovery_changed");
                    try { SavePhase(CompletionEffectPhase.Entered, null); }
                    catch { drain.ReleaseFinishedEffect(); throw; }
                    entered = true;
                }
                if (context.Frozen.Action != AutomationCompletionAction.Exit) return _native.Invoke(context.Frozen.Action);
                _hostExit.RequestExit();
                return new CompletionNativeResult(CompletionNativeDisposition.Accepted, "completion_host_exit_requested");
            });
        }
        catch (UnauthorizedAccessException) when (!entered) { return; }
        catch when (entered) { result = new(CompletionNativeDisposition.Unknown, "completion_native_outcome_unknown"); }

        lock (_gate)
        {
            var phase = result.Disposition switch
            {
                CompletionNativeDisposition.Accepted => CompletionEffectPhase.Accepted,
                CompletionNativeDisposition.Rejected => CompletionEffectPhase.Failed,
                _ => CompletionEffectPhase.Unknown
            };
            SavePhase(phase, result.ReasonCode);
            if (phase == CompletionEffectPhase.Unknown) ReportFailure("completion_native_outcome_unknown");
            else if (phase == CompletionEffectPhase.Failed || context.Frozen.Action == AutomationCompletionAction.Hibernate)
            { drain.ReleaseFinishedEffect(); _drain = null; }
            else if (context.Frozen.Action is AutomationCompletionAction.Shutdown or AutomationCompletionAction.Restart)
                _hostExit.RequestExit();
        }
    }

    private bool Cancel(Guid operationId, bool force)
    {
        if (_drain?.OperationId != operationId || _current is { Phase: not CompletionEffectPhase.Countdown }) return false;
        if (!force && (_current is not { } current || !CompletionActionPolicy.CanCancel(current.Frozen.Action))) return false;
        if (_current is not null) SavePhase(CompletionEffectPhase.Cancelled, "completion_cancelled");
        _drain.Dispose();
        _drain = null;
        _pending.Clear();
        _countdown?.Cancel();
        return true;
    }

    private void SavePhase(CompletionEffectPhase phase, string? reason)
    {
        var snapshot = _current! with { Phase = phase, ReasonCode = reason };
        CompletionActionStartup.Save(_database, _lease, snapshot, insert: false);
        _current = snapshot;
    }

    private void ReportFailure(string reason)
    {
        var hold = new RecoveryResourceHold(PendingOperationId ?? Guid.NewGuid(), "completion:state", reason);
        var holds = _recovery.Current.ResourceHolds.Where(item => item.Owner == RecoveryHoldOwner.CompletionActions)
            .Where(item => item.OperationId != hold.OperationId).Append(hold).ToArray();
        _recovery.UpdateResourceHolds(RecoveryHoldOwner.CompletionActions, holds);
        FailureCode = reason;
    }

    private void OnRecoveryChanged() => _recoveryChanged.Pulse();
    private static bool IsStateFailure(Exception error) => error is IOException or InvalidOperationException or JsonException or
        SqliteException or UnauthorizedAccessException or ArgumentException;

    private sealed record Countdown(HostCompletionDrain Drain, CompletionAuthorizationContext Context, CancellationTokenSource Cancellation);
}
