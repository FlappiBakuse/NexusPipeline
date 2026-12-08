using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using NexusPipeline.Core.Execution;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Media;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Execution;

internal enum AndroidCommandPurpose { InitialReadiness, Startup, AwaitReadiness }

[SupportedOSPlatform("windows")]
internal sealed class AndroidTargetStage : IDisposable
{
    private readonly NexusPipeline.Platform.Serialization.Protocol.ExecutionTarget _target;
    private readonly AndroidControlSession _control;
    private readonly ExecutionTimeBudget _budget;
    private readonly Func<TimeSpan> _bindingRemaining;
    private Func<ExecutionStopReason?>? _readStop;
    private bool _cleanupStarted, _finished;

    internal AndroidTargetStage(AcceptedExecutionAdmission accepted, ExecutionPlanStep step,
        BindingRawAllowance raw, Func<TimeSpan> bindingRemaining, NexusStateDatabase database)
    {
        _target = step.Target ?? throw new IOException("execution_android_target_required");
        _budget = accepted.Prepared.TimeBudget;
        _bindingRemaining = bindingRemaining;
        _control = new(accepted, step, raw, database);
    }

    internal TargetExecutionOutcome? Outcome { get; private set; }
    internal TargetCleanupFact? Cleanup { get; private set; }
    internal bool CanRunMain => Outcome is TargetExecutionOutcome.Skipped or TargetExecutionOutcome.ControlledReady;
    internal TimeSpan StopTimeout => _control.StopTimeout;

    internal async Task<ExecutionStopReason?> RunAsync(Func<ExecutionStopReason?> readStop, CancellationToken hostStopping)
    {
        _readStop = readStop;
        if (readStop() is { } initial) return Stop(initial);
        if (!RequiresReadiness(_target)) { Outcome = TargetExecutionOutcome.Skipped; return null; }
        var clock = Stopwatch.StartNew();
        var wait = TimeSpan.FromSeconds(_target.WaitSeconds);
        (AndroidCommandPurpose Purpose, AndroidCommandResult Result)? previous = null;
        while (true)
        {
            if (readStop() is { } requested) return Stop(requested);
            var next = Next(_control.Target, previous, _target.LaunchByHost);
            if (next is null) { Outcome = TargetExecutionOutcome.ControlledReady; return null; }
            var remaining = Min(wait - clock.Elapsed, _bindingRemaining(), _budget.Read().Remaining);
            if (remaining <= TimeSpan.Zero) break;
            var observation = await _control.RunAsync(next.Value.Action, remaining, readStop, hostStopping).ConfigureAwait(false);
            if (readStop() is { } after) return Stop(after);
            if (wait - clock.Elapsed <= TimeSpan.Zero || _bindingRemaining() <= TimeSpan.Zero) break;
            if (observation.State is ExecutionAndroidState.Failed or ExecutionAndroidState.Unknown)
            {
                Outcome = observation.State == ExecutionAndroidState.Failed
                    ? TargetExecutionOutcome.LaunchFailed : TargetExecutionOutcome.ReadinessUnknown;
                return null;
            }
            previous = (next.Value.Purpose, observation);
            if (Ready(_control.Target, observation) &&
                (_control.Target.Package is not null || next.Value.Purpose == AndroidCommandPurpose.AwaitReadiness))
            {
                Outcome = TargetExecutionOutcome.ControlledReady;
                return null;
            }
            if (next.Value.Purpose == AndroidCommandPurpose.AwaitReadiness)
            {
                remaining = Min(wait - clock.Elapsed, _bindingRemaining(), TimeSpan.FromSeconds(1));
                if (remaining <= TimeSpan.Zero) break;
                await Task.WhenAny(Task.Delay(remaining), _control.ObserveOperationChange()).ConfigureAwait(false);
            }
        }
        Outcome = TargetExecutionOutcome.ReadinessTimedOut;
        return null;
    }

    private ExecutionStopReason Stop(ExecutionStopReason reason) { Outcome = TargetExecutionOutcome.StoppedByRequest; return reason; }

    internal void StartMain(Action start)
    {
        RequireReady(); start();
    }

    internal PreparedAndroidDevice PrepareDevice(StepEvidenceBinding primary)
    {
        RequireReady(); return new(_control, primary);
    }

    internal PreparedCaptureContext PrepareCapture(StepEvidenceBinding primary)
    {
        RequireReady(); return new(_control, primary);
    }

    private void RequireReady()
    {
        if (!CanRunMain || _cleanupStarted || _readStop?.Invoke() is not null)
            throw new IOException("execution_android_target_unavailable");
        _control.RequireLive();
    }

    internal async Task FinishAsync(ExecutionTargetCleanup decision)
    {
        if (_finished) return;
        _cleanupStarted = true;
        var clock = Stopwatch.StartNew();
        var closeDevice = decision.Device == TargetCleanupAction.ShutdownAndroid;
        try
        {
            Cleanup = await CleanAsync().ConfigureAwait(false);
        }
        finally { await _control.FinishAsync(retain: !closeDevice).ConfigureAwait(false); }
        _finished = true;

        async Task<TargetCleanupFact> CleanAsync()
        {
            if (decision.Application == TargetCleanupAction.None && !closeDevice)
                return new(TargetCleanupOutcome.NotRequired, "execution_android_cleanup_not_required");
            if (_control.Target.Driver == "mumu")
            {
                var mapping = await Command(ExecutionAndroidAction.DeviceState).ConfigureAwait(false);
                if (mapping.Interpretation != TargetCommandObservation.Complete ||
                    mapping.State is not (ExecutionAndroidState.Ready or ExecutionAndroidState.NotReady or ExecutionAndroidState.Booting))
                    return new(TargetCleanupOutcome.Unverified, "execution_mumu_current_mapping_unproven");
            }
            if (decision.Application == TargetCleanupAction.StopAndroidApplication)
            {
                var app = await Command(ExecutionAndroidAction.StopApplication).ConfigureAwait(false);
                if (app.State != ExecutionAndroidState.ApplicationStopRequested) return Failure(app);
            }
            if (closeDevice)
            {
                var shutdown = await Command(ExecutionAndroidAction.Shutdown).ConfigureAwait(false);
                if (shutdown.State != ExecutionAndroidState.ShutdownRequested) return Failure(shutdown);
                var consecutive = 0;
                while (clock.Elapsed < StopTimeout)
                {
                    var probe = await Command(ExecutionAndroidAction.OfflineProbe).ConfigureAwait(false);
                    if (probe.State is not (ExecutionAndroidState.Online or ExecutionAndroidState.Offline)) return Failure(probe);
                    consecutive = probe.State == ExecutionAndroidState.Offline ? consecutive + 1 : 0;
                    if (consecutive == 2) return new(TargetCleanupOutcome.Completed, "execution_android_shutdown_verified");
                    var remaining = StopTimeout - clock.Elapsed;
                    if (remaining > TimeSpan.Zero)
                        await Task.Delay(remaining < TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                }
                return new(TargetCleanupOutcome.Unverified, "execution_android_shutdown_unverified");
            }
            return new(TargetCleanupOutcome.Completed, "execution_android_cleanup_verified");
        }

        Task<AndroidCommandResult> Command(ExecutionAndroidAction action) =>
            _control.RunAsync(action, StopTimeout - clock.Elapsed, () => null, default);

        static TargetCleanupFact Failure(AndroidCommandResult result) => result.State == ExecutionAndroidState.Failed
            ? new(TargetCleanupOutcome.Failed, "execution_android_cleanup_failed")
            : new(TargetCleanupOutcome.Unverified, "execution_android_cleanup_unverified");
    }

    private static TimeSpan Min(TimeSpan first, TimeSpan second, TimeSpan third) =>
        TimeSpan.FromTicks(Math.Min(first.Ticks, Math.Min(second.Ticks, third.Ticks)));

    internal static (AndroidCommandPurpose Purpose, ExecutionAndroidAction Action)? Next(ExecutionTargetAndroid target,
        (AndroidCommandPurpose Purpose, AndroidCommandResult Result)? observed, bool canLaunch)
    {
        var controlsDevice = canLaunch && (target.Driver == "mumu" ||
            target.Emulator is { } emulator && ExecutionAndroidCommands.SupportsDevicePower(emulator));
        if (observed is null)
            return controlsDevice ? (AndroidCommandPurpose.InitialReadiness, ExecutionAndroidAction.DeviceState)
                : (AndroidCommandPurpose.Startup, ExecutionAndroidAction.Connect);
        var (purpose, result) = observed.Value;
        return result.Action switch
        {
            ExecutionAndroidAction.DeviceState when purpose == AndroidCommandPurpose.AwaitReadiness && Ready(target, result) => null,
            ExecutionAndroidAction.DeviceState when purpose == AndroidCommandPurpose.AwaitReadiness &&
                result.State is ExecutionAndroidState.NotReady or ExecutionAndroidState.Booting =>
                (AndroidCommandPurpose.AwaitReadiness, ExecutionAndroidAction.DeviceState),
            ExecutionAndroidAction.DeviceState when controlsDevice && result.State == ExecutionAndroidState.NotReady =>
                (AndroidCommandPurpose.Startup, ExecutionAndroidAction.LaunchDevice),
            ExecutionAndroidAction.DeviceState when controlsDevice && result.State is ExecutionAndroidState.Ready or ExecutionAndroidState.Booting =>
                (AndroidCommandPurpose.Startup, ExecutionAndroidAction.Connect),
            ExecutionAndroidAction.LaunchDevice when controlsDevice && result.State == ExecutionAndroidState.LaunchRequested =>
                (AndroidCommandPurpose.Startup, ExecutionAndroidAction.Connect),
            ExecutionAndroidAction.Connect when result.State == ExecutionAndroidState.Connected && target.Package is null =>
                (AndroidCommandPurpose.AwaitReadiness, ExecutionAndroidAction.DeviceState),
            ExecutionAndroidAction.Connect when result.State == ExecutionAndroidState.Connected =>
                (AndroidCommandPurpose.InitialReadiness, ExecutionAndroidAction.Foreground),
            ExecutionAndroidAction.Foreground when result.State == ExecutionAndroidState.Foreground && result.ForegroundPackage == target.Package => null,
            ExecutionAndroidAction.Foreground when result.State == ExecutionAndroidState.Foreground &&
                purpose == AndroidCommandPurpose.InitialReadiness =>
                (AndroidCommandPurpose.Startup, ExecutionAndroidAction.StartApplication),
            ExecutionAndroidAction.StartApplication when result.State == ExecutionAndroidState.ApplicationStartRequested =>
                (AndroidCommandPurpose.AwaitReadiness, ExecutionAndroidAction.Foreground),
            ExecutionAndroidAction.Foreground when result.State == ExecutionAndroidState.Foreground &&
                purpose == AndroidCommandPurpose.AwaitReadiness =>
                (AndroidCommandPurpose.AwaitReadiness, ExecutionAndroidAction.Foreground),
            _ => throw new IOException("execution_android_predecessor_not_authorized")
        };
    }

    internal static bool RequiresReadiness(NexusPipeline.Platform.Serialization.Protocol.ExecutionTarget target) => target.LaunchByHost || target.Android?.Package is null;

    internal static bool Ready(ExecutionTargetAndroid target, AndroidCommandResult? observation) =>
        observation is { Interpretation: TargetCommandObservation.Complete } &&
        (target.Package is null ? observation.State == ExecutionAndroidState.Ready :
            observation.State == ExecutionAndroidState.Foreground && observation.ForegroundPackage == target.Package);

    public void Dispose() => _control.Dispose();
}

[SupportedOSPlatform("windows")]
internal sealed class AndroidControlSession : IDisposable
{
    internal const int MaximumBindingRawBytes = 20 * 1024 * 1024;
    private const int MaximumCommandOutput = 2 * 1024 * 1024;
    private readonly AcceptedExecutionAdmission _accepted;
    private readonly BindingRawAllowance _raw;
    private readonly NexusStateDatabase _database;
    private readonly ExecutionPlanStep _step;
    private readonly Guid _instance, _attempt;
    private OwnedWorkerJob? _launch;
    private bool _finished;
    internal ExecutionTargetAndroid Target { get; }
    internal ExecutionValuesInterpreterImage? CaptureBroker { get; }
    internal TimeSpan StopTimeout { get; }

    internal AndroidControlSession(AcceptedExecutionAdmission accepted, ExecutionPlanStep step, BindingRawAllowance raw, NexusStateDatabase database)
    {
        _accepted = accepted; _step = step; _raw = raw; _database = database;
        var total = accepted.Prepared.Total.Plan.ReadWire();
        _instance = Guid.Parse(total.InstanceId);
        _attempt = Guid.Parse(accepted.Prepared.Attempt.Plan.ReadWire().AttemptId);
        Target = step.Target?.Android ?? throw new IOException("execution_android_target_required");
        CaptureBroker = total.CaptureRuntime?.Broker;
        StopTimeout = TimeSpan.FromSeconds(Math.Min(total.Budget.StopTimeoutSeconds, 60));
    }

    internal Task ObserveOperationChange() => _database.OperationsChanged.Observe();

    internal void RequireLive()
    {
        if (_finished || !_accepted.Root.IsActive) throw new IOException("execution_android_control_closed");
        _accepted.Prepared.RequireLive();
        if (Target.Emulator is { } emulator)
            (_accepted.Prepared.Emulators ?? throw new IOException("emulator_runtime_owner_unavailable"))
                .RequireActivation(emulator, Guid.Parse(_step.ScriptId));
    }

    internal ValueTask RequireTargetAsync(CancellationToken cancellation, bool beforeConnect = false, bool managerCommand = false)
    {
        RequireLive();
        if (Target.Emulator is not { } emulator) return ValueTask.CompletedTask;
        return (_accepted.Prepared.Emulators ?? throw new IOException("emulator_runtime_owner_unavailable"))
            .RequireRuntimeAsync(Target, Guid.Parse(_step.ScriptId), cancellation,
                beforeConnect && _step.Target!.WaitSeconds > 0 && ExecutionAndroidCommands.SupportsDevicePower(emulator), managerCommand);
    }

    internal async Task<AndroidCommandResult> RunAsync(ExecutionAndroidAction action, TimeSpan timeout,
        Func<ExecutionStopReason?> stop, CancellationToken cancellation)
    {
        if (timeout <= TimeSpan.Zero) return AndroidCommandOutput.Unknown(action, TargetCommandObservation.Unverified);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        bool managedProbe = ExecutionAndroidCommands.ManagedMuMuProbe(Target, action);
        var tool = Target.Emulator is { } emulator && (managedProbe || action is ExecutionAndroidAction.LaunchDevice or ExecutionAndroidAction.Shutdown)
            ? emulator.Control : Target.Tool;
        var arguments = ExecutionAndroidCommands.DeriveFrozen(Target, action).Arguments;
        var running = RunCommand();
        while (!running.IsCompleted)
        {
            var changed = ObserveOperationChange();
            if (stop() is not null) { deadline.Cancel(); break; }
            await Task.WhenAny(running, changed).ConfigureAwait(false);
        }
        try { return await running.ConfigureAwait(false); }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        { return AndroidCommandOutput.Unknown(action, TargetCommandObservation.Unverified); }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or UnauthorizedAccessException or DecoderFallbackException ||
            error is IOException and not { Message: "execution_target_stop_unconfirmed" })
        { return AndroidCommandOutput.Unknown(action, TargetCommandObservation.Unverified); }

        async Task<AndroidCommandResult> RunCommand()
        {
            await RequireTargetAsync(deadline.Token, action == ExecutionAndroidAction.Connect,
                managedProbe || action is ExecutionAndroidAction.LaunchDevice or ExecutionAndroidAction.Shutdown).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            if (action == ExecutionAndroidAction.LaunchDevice && Target.Emulator is { Launch.Detached: true })
            {
                _launch = new();
                _launch.StartFrozen(tool.Path, arguments, Path.GetDirectoryName(tool.Path)!, _instance, _attempt,
                    _ => deadline.Token.ThrowIfCancellationRequested(), null, CommandLineSyntax.ArgumentVector, null, false);
                return new(action, ExecutionAndroidState.LaunchRequested, null) { Interpretation = TargetCommandObservation.OwnedHandoff };
            }
            var result = await OwnedCaptureCommand.RunAsync(tool, arguments.ToArray(), _instance, _attempt, MaximumCommandOutput,
                MaximumCommandOutput, checked((int)StopTimeout.TotalMilliseconds),
                (_, _) => deadline.Token.ThrowIfCancellationRequested(), deadline.Token).ConfigureAwait(false);
            if (!_raw.TryRecord(result.StandardOutput.Length + result.StandardError.Length) || result.ExitCode is not { } code)
                return AndroidCommandOutput.Unknown(action, TargetCommandObservation.Incomplete);
            var encoding = new UTF8Encoding(false, true);
            var stdout = encoding.GetString(result.StandardOutput); var stderr = encoding.GetString(result.StandardError);
            if (managedProbe)
                return AndroidCommandOutput.InterpretManagedMuMu(action, Target.Endpoint,
                    int.Parse(arguments[^1], CultureInfo.InvariantCulture), code, stdout, stderr);
            var mapping = Target.Mapping;
            return AndroidCommandOutput.Interpret(action, Target.Driver == "mumu" ? ExecutionAndroidDriver.MuMu : ExecutionAndroidDriver.GenericAdb,
                mapping?.Index.ToString(CultureInfo.InvariantCulture), mapping is null ? null : checked((int)mapping.EndpointPort),
                Target.Endpoint, code, stdout, stderr);
        }
    }

    internal async Task FinishAsync(bool retain)
    {
        if (_finished) return;
        if (_launch is { } job)
        {
            if (retain) job.RetainTarget();
            else if (!await job.StopAsync(StopTimeout).ConfigureAwait(false))
                throw new IOException("execution_target_stop_unconfirmed");
        }
        _finished = true;
    }

    public void Dispose() => _launch?.Dispose();
}

internal sealed record AndroidCaptureFacts(string Endpoint, long? MuMuIndex);

[SupportedOSPlatform("windows")]
internal sealed class PreparedCaptureContext(AndroidControlSession owner, StepEvidenceBinding primary)
{
    internal StepEvidenceBinding Primary { get; } = primary;

    internal (AndroidCaptureFacts Facts, ExecutionValuesInterpreterImage Tool, ImmutableArray<string> Arguments) ReadFrozen() => Use(facts =>
        (facts, owner.Target.Tool, facts.MuMuIndex is null ?
            ExecutionAndroidCommands.DeriveFrozen(owner.Target, ExecutionAndroidAction.Screenshot).Arguments : []));

    internal (AndroidCaptureFacts Facts, ExecutionValuesInterpreterImage Broker, ExecutionValuesInterpreterImage Manager,
        ExecutionValuesInterpreterImage? Tool) ReadMuMuFrozen() => Use(facts =>
        (facts, owner.CaptureBroker ?? throw new IOException("execution_capture_android_unbound"), owner.Target.Tool, owner.Target.ScreenshotTool));

    internal T Use<T>(Func<AndroidCaptureFacts, T> action)
    {
        owner.RequireLive();
        return action(new(owner.Target.Endpoint, owner.Target.Mapping?.Index));
    }

    internal ValueTask RequireCurrentAsync(CancellationToken cancellation) => owner.RequireTargetAsync(cancellation);
}
