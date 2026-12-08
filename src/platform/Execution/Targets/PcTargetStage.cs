using NexusPipeline.Core.Execution;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Processes;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.Versioning;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
internal sealed class PcTargetStage : IDisposable
{
    private readonly AcceptedExecutionAdmission _accepted;
    private readonly ExecutionPlanStep _step;
    private readonly Guid _instanceId, _attemptId;
    private Func<ExecutionStopReason?>? _readStop;
    private readonly string _image;
    private readonly PcReadinessMode _mode;
    private readonly TimeSpan _stopTimeout;
    private readonly Func<bool>? _bindingExpired;
    private readonly object _gate = new();
    private OwnedWorkerJob? _process;
    private PcTargetReadiness? _readiness;
    private PcTargetReadiness? _captureReadiness;
    private readonly HashSet<PreparedPcWindow> _windows = [];
    private bool _captureClosing;
    private TargetExecutionOutcome? _outcome;
    private bool _attempted, _targetStopped, _cleanupFinished, _disposed;

    internal PcTargetStage(AcceptedExecutionAdmission accepted, ExecutionPlanStep step, Func<bool> bindingExpired)
    {
        _accepted = accepted; _step = step; _bindingExpired = bindingExpired;
        var total = accepted.Prepared.Total.Plan.ReadWire();
        _instanceId = Guid.Parse(total.InstanceId);
        _attemptId = Guid.Parse(accepted.Prepared.Attempt.Plan.ReadWire().AttemptId);
        var pc = step.Target?.Pc ?? throw new IOException("execution_pc_target_required");
        _image = pc.ReadyExecutable;
        _mode = pc.ReadinessMode == "process" ? PcReadinessMode.Process : PcReadinessMode.VisibleWindow;
        _stopTimeout = TimeSpan.FromSeconds(Math.Min(total.Budget.StopTimeoutSeconds, 60));
    }

    internal TargetExecutionOutcome? Outcome => _outcome;
    internal bool CanRunMain => _outcome is TargetExecutionOutcome.Skipped or
        TargetExecutionOutcome.ExternalReady or TargetExecutionOutcome.OwnedReady;

    internal async Task<ExecutionStopReason?> RunAsync(Func<ExecutionStopReason?> readStop, CancellationToken hostStopping)
    {
        lock (_gate)
        {
            Verify();
            if (_attempted) throw new IOException("execution_target_stage_already_attempted");
            _attempted = true; _readStop = readStop;
        }
        if (ReadStop(hostStopping) is { } initial) return DeferStop(initial);
        if (_bindingExpired?.Invoke() == true) { Record(TargetExecutionOutcome.Blocked); return null; }
        if (!_step.Target!.LaunchByHost)
        {
            Record(TargetExecutionOutcome.Skipped); return null;
        }
        var observed = Capture(hostStopping);
        if (ReadStop(hostStopping) is { } afterObservation) return DeferStop(afterObservation);
        if (_bindingExpired?.Invoke() == true) { Record(TargetExecutionOutcome.Blocked); return null; }
        var action = TargetLifecyclePolicy.Launch(new(ExecutionTargetKind.Pc, true, _step.Target.ForceCloseAtEnd),
            observed, ExecutionTargetAuthority.ExternalReadinessOnly, null);
        if (action == TargetLaunchAction.UseReady)
        {
            Record(TargetExecutionOutcome.ExternalReady); return null;
        }
        if (action != TargetLaunchAction.Start)
        {
            Record(TargetExecutionOutcome.Blocked); return null;
        }
        if (ReadStop(hostStopping) is { } beforeStart) return DeferStop(beforeStart);
        _process = new(kernelIdentityOnly: true);
        var launch = _step.Target.Pc!.Launch;
        try
        {
            _process.StartFrozen(launch.CommandPath, launch.Arguments, launch.WorkingDirectory, _instanceId, _attemptId,
                _ => { }, null, launch.LaunchKind == "command" ? CommandLineSyntax.CommandInterpreter : CommandLineSyntax.ArgumentVector,
                null, false);
        }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        {
            if (ReadStop(hostStopping) is { } stopped) return DeferStop(stopped);
            await StopOwnedAsync().ConfigureAwait(false);
            Record(TargetExecutionOutcome.LaunchFailed); return null;
        }
        var wait = Stopwatch.StartNew();
        while (true)
        {
            if (ReadStop(hostStopping) is { } requested) return DeferStop(requested);
            if (_bindingExpired?.Invoke() == true)
            {
                await StopOwnedAsync().ConfigureAwait(false); Record(TargetExecutionOutcome.ReadinessTimedOut); return null;
            }
            var state = Capture(hostStopping);
            if (ReadStop(hostStopping) is { } afterPoll) return DeferStop(afterPoll);
            if (state == ExecutionTargetReadiness.Ready)
            {
                try
                {
                    _readiness!.UseOwned(_process, _ => true);
                    Record(TargetExecutionOutcome.OwnedReady); return null;
                }
                catch (IOException error)
                {
                    if (ReadStop(hostStopping) is { } stopped) return DeferStop(stopped);
                    if (error.Message is not ("execution_target_not_owned_by_job" or "execution_target_readiness_expired")) throw;
                    await StopOwnedAsync().ConfigureAwait(false);
                    Record(TargetExecutionOutcome.ReadinessUnknown); return null;
                }
            }
            if (state == ExecutionTargetReadiness.Unknown)
            {
                await StopOwnedAsync().ConfigureAwait(false);
                Record(TargetExecutionOutcome.ReadinessUnknown); return null;
            }
            if (wait.Elapsed >= TimeSpan.FromSeconds(_step.Target.WaitSeconds))
            {
                await StopOwnedAsync().ConfigureAwait(false);
                Record(TargetExecutionOutcome.ReadinessTimedOut); return null;
            }
            var remaining = _accepted.Prepared.TimeBudget.Limit(TimeSpan.FromMilliseconds(100));
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining).ConfigureAwait(false);
        }
    }

    internal void StartMain(Action start)
    {
        lock (_gate)
        {
            Verify();
            if (!CanRunMain || ReadStop(CancellationToken.None) is not null)
                throw new IOException("execution_target_main_start_unavailable");
            if (_outcome == TargetExecutionOutcome.Skipped) { start(); return; }
            _readiness!.RequireExpected(_image, _mode);
            if (_outcome == TargetExecutionOutcome.ExternalReady) _readiness.Use(_ => { start(); return true; });
            else _readiness.UseOwned(_process!, _ => { start(); return true; });
        }
    }

    internal PreparedPcWindow PrepareWindow()
    {
        lock (_gate)
        {
            VerifyWindowAdmission();
            if (_windows.Count >= 16) throw new IOException("execution_capture_borrow_limit");
            if (_windows.FirstOrDefault() is { } existing)
                return UseWindow(existing, facts => { var borrow = new PreparedPcWindow(this, facts); _windows.Add(borrow); return borrow; });
            if (_outcome == TargetExecutionOutcome.Skipped)
                _captureReadiness = PcTargetReadiness.Capture(_image, CancellationToken.None, _mode);
            try { return UseCurrentReady(members =>
            {
                foreach (var process in members.OrderBy(item => item.ProcessId))
                {
                    var observed = WindowSnapshotProbe.Capture(process.ProcessId, "", CancellationToken.None);
                    if (observed.Truncated) throw new IOException("execution_capture_window_inventory_incomplete");
                    foreach (var window in observed.Windows)
                    {
                        var handle = long.Parse(window.Hwnd, System.Globalization.CultureInfo.InvariantCulture);
                        (int Width, int Height) dimensions;
                        try { dimensions = NexusPipeline.Platform.Media.WindowCaptureWorker.Dimensions(new IntPtr(handle), process.ProcessId); }
                        catch (IOException) { continue; }
                        var borrow = new PreparedPcWindow(this, new(_instanceId, _attemptId, process, handle, dimensions.Width, dimensions.Height));
                        _windows.Add(borrow); return borrow;
                    }
                }
                throw new IOException("execution_capture_window_unavailable");
            }); }
            catch { _captureReadiness?.Dispose(); _captureReadiness = null; throw; }
        }
    }

    internal T UseWindow<T>(PreparedPcWindow actual, Func<PcWindowFacts, T> effect)
    {
        lock (_gate)
        {
            VerifyWindowAdmission();
            if (!_windows.Contains(actual))
                throw new IOException("execution_capture_window_unbound");
            return UseCurrentReady(members =>
            {
                var facts = actual.Facts;
                if (!members.Contains(facts.Process) || NexusPipeline.Platform.Media.WindowCaptureWorker.Dimensions(new IntPtr(facts.WindowHandle), facts.Process.ProcessId) !=
                    (facts.Width, facts.Height)) throw new IOException("execution_capture_window_changed");
                return effect(facts);
            });
        }
    }

    internal void ReleaseWindow(PreparedPcWindow actual)
    {
        lock (_gate)
        {
            if (!_windows.Remove(actual)) throw new IOException("execution_capture_window_unbound");
            if (_windows.Count == 0) { _captureReadiness?.Dispose(); _captureReadiness = null; }
        }
    }

    internal void ReleaseInput(PreparedPcWindow actual, IReadOnlyList<int> keys, long? pointer, string mouseMethod, string keyboardMethod)
    {
        lock (_gate)
        {
            Verify();
            if (_cleanupFinished || !_windows.Contains(actual))
                throw new IOException("execution_device_release_unbound");
            // Closing admission may release only input already owned by this original borrow.
            UseCurrentReady(members => {
                if (!members.Contains(actual.Facts.Process)) throw new IOException("execution_device_release_unbound");
                PcDeviceInput.Release(actual.Facts, keys, pointer, mouseMethod, keyboardMethod); return true;
            });
        }
    }

    private T UseCurrentReady<T>(Func<ImmutableArray<KernelProcessIdentity>, T> read)
    {
        var observation = _outcome == TargetExecutionOutcome.Skipped ? _captureReadiness : _readiness;
        if (observation is null) throw new IOException("execution_capture_observation_missing");
        observation.RequireExpected(_image, _mode);
        return _outcome == TargetExecutionOutcome.OwnedReady ? observation.UseOwned(_process!, read) : observation.Use(read);
    }

    private void VerifyWindowAdmission()
    {
        Verify();
        var observingOnly = _outcome == TargetExecutionOutcome.Skipped && _step.Target is { LaunchByHost: false };
        if (_captureClosing || _cleanupFinished ||
            !observingOnly && (_readiness is null || _outcome is not
                (TargetExecutionOutcome.OwnedReady or TargetExecutionOutcome.ExternalReady)) ||
            ReadStop(CancellationToken.None) is not null) throw new IOException("execution_capture_admission_closed");
    }

    internal async Task FinishAsync(ExecutionTargetCleanup cleanup)
    {
        lock (_gate)
        {
            Verify();
            if (_windows.Count != 0) throw new IOException("execution_capture_collection_pending");
            _captureClosing = true;
        }
        if (_cleanupFinished) return;
        if (_process is not null && !_targetStopped)
        {
            if (cleanup.Application == TargetCleanupAction.RetainOwned && _outcome == TargetExecutionOutcome.OwnedReady)
                _process.RetainTarget();
            else await StopOwnedAsync().ConfigureAwait(false);
        }
        _readiness?.Dispose(); _readiness = null; _cleanupFinished = true;
    }

    private ExecutionTargetReadiness Capture(CancellationToken cancellation)
    {
        _readiness?.Dispose(); _readiness = null;
        try
        {
            _readiness = PcTargetReadiness.Capture(_image, cancellation, _mode);
            _readiness.RequireExpected(_image, _mode);
            return _readiness.State;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return ExecutionTargetReadiness.Unknown; }
        catch (Exception error) when (error is IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        { return ExecutionTargetReadiness.Unknown; }
    }

    private async Task StopOwnedAsync()
    {
        if (_targetStopped || _process is null) return;
        if (!await _process.StopAsync(_stopTimeout).ConfigureAwait(false)) throw new IOException("execution_target_stop_unconfirmed");
        _targetStopped = true;
    }

    private ExecutionStopReason DeferStop(ExecutionStopReason reason)
    {
        _outcome = TargetExecutionOutcome.StoppedByRequest; return reason;
    }

    private void Record(TargetExecutionOutcome outcome) => _outcome = outcome;

    private ExecutionStopReason? ReadStop(CancellationToken hostStopping) =>
        _readStop?.Invoke() ?? (hostStopping.IsCancellationRequested ? ExecutionStopReason.Interrupted :
            _accepted.Prepared.TimeBudget.Read().Remaining == TimeSpan.Zero ? ExecutionStopReason.TotalBudgetExhausted : null);

    private void Verify()
    {
        ObjectDisposedException.ThrowIf(_disposed, this); _accepted.Prepared.RequireLive();
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (!_cleanupFinished) throw new IOException("execution_target_stage_collection_pending");
        _process?.Dispose(); _readiness?.Dispose(); _captureReadiness?.Dispose(); _disposed = true;
    }
}

internal sealed record PcWindowFacts(Guid InstanceId, Guid AttemptId, KernelProcessIdentity Process,
    long WindowHandle, int Width, int Height);

[SupportedOSPlatform("windows")]
internal sealed class PreparedPcWindow : IDisposable
{
    private readonly PcTargetStage _owner;
    private int _disposed;
    internal PcWindowFacts Facts { get; }

    internal PreparedPcWindow(PcTargetStage owner, PcWindowFacts facts)
    { _owner = owner; Facts = facts; }

    internal T Use<T>(Func<PcWindowFacts, T> effect)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        return _owner.UseWindow(this, effect);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) _owner.ReleaseWindow(this);
    }
}
