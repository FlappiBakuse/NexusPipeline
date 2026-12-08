using System.Runtime.Versioning;
using NexusPipeline.Core.Media;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Core.Records;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
internal sealed class StepLiveMedia
{
    private readonly ExecutionLiveMedia _owner;
    private readonly RuntimeInstance _instance;
    private readonly InstanceLease _lease;
    private readonly AcceptedExecutionAdmission _accepted;
    private readonly StepWriterScope _scope;
    private readonly ConfigurationWriterProcess? _writer;
    private readonly ScriptConfigRunSession? _controller;
    private readonly PcTargetStage? _pc;
    private readonly AndroidTargetStage? _android;
    private readonly StepEvidenceBinding _binding;
    private readonly TimeSpan _stopTimeout;
    private readonly CancellationTokenSource _stopping = new();
    private readonly SemaphoreSlim _capture = new(1, 1);
    private ExecutionLiveMedia.Step? _registration;

    internal StepLiveMedia(ExecutionLiveMedia owner, RuntimeInstance instance,
        InstanceLease lease, AcceptedExecutionAdmission accepted, StepWriterScope scope,
        ConfigurationWriterProcess? writer, ScriptConfigRunSession? controller, PcTargetStage? pc,
        AndroidTargetStage? android, TimeSpan stopTimeout, StepEvidenceBinding binding)
    {
        _owner = owner; _instance = instance; _lease = lease; _accepted = accepted; _scope = scope;
        _writer = writer; _controller = controller; _pc = pc; _android = android; _stopTimeout = stopTimeout;
        _binding = binding;
    }

    internal void PublishStarted() => _registration = _owner.Register(_accepted.Identity.SubjectId,
        new(_binding.InstanceId, _binding.RunId, _binding.AttemptId), RequireLive, CaptureAsync,
        _pc is not null ? "pc_game" : _android is not null ? "emulator" : null);

    private void RequireLive()
    {
        if (_stopping.IsCancellationRequested || !_accepted.Root.IsActive ||
            _accepted.Prepared.TimeBudget.Read().Remaining == TimeSpan.Zero) throw Closed();
        if (_lease.PublishExecution(_scope.VerifyReadOnly).IsDispatchClosed) throw Closed();
        if (_writer is not null) _writer.UsePrimaryParent(_binding, RequireMember);
        else (_controller ?? throw Closed()).UsePrimaryParent(_binding, RequireMember);

        static bool RequireMember(OwnedWorkerJob job, OwnedWorkerIdentity root) => job.UseObservedMember(
            new(root.ProcessId, root.CreatedAtUtc, root.ImagePath, root.ImageSha256, root.UserSid, root.IsElevated), () => true);
    }

    private async ValueTask<PreviewImage> CaptureAsync(CancellationToken cancellation)
    {
        try { return await CaptureDeviceAsync(cancellation, "printWindow", scalePreview: true).ConfigureAwait(false); }
        catch (IOException error) when (error.Message == "execution_capture_window_unavailable")
        { RequireLive(); throw new PreviewUnavailableException(PreviewAvailability.WindowNotReady); }
        catch (IOException error) when (error.Message == "run_live_capture_backend_unavailable")
        { RequireLive(); throw new PreviewUnavailableException(PreviewAvailability.Unavailable); }
    }

    internal async ValueTask<PreviewImage> CaptureDeviceAsync(CancellationToken cancellation, string captureMethod, bool scalePreview)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _stopping.Token);
        var token = linked.Token;
        await _capture.WaitAsync(token).ConfigureAwait(false);
        try
        {
            RequireLive();
            using var process = CreateCapture(captureMethod, scalePreview);
            await process.CaptureAsync(_stopTimeout, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var frame = process.ReadLiveFrame();
            if (scalePreview && _pc is null)
                frame = await NexusPipeline.Platform.Media.PreviewScaler.ScaleAsync(frame, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            RequireLive();
            return frame;
        }
        finally { _capture.Release(); }
    }

    private IExecutionCaptureProcess CreateCapture(string captureMethod, bool scalePreview)
    {
        var id = Guid.NewGuid();
        var budget = _accepted.Prepared.TimeBudget;
        if (_pc is not null)
        {
            var runtime = _accepted.Prepared.Total.Plan.ReadWire().CaptureRuntime ?? throw Closed();
            var window = _pc.PrepareWindow();
            try { return new WindowCaptureProcess(_instance, id, window, runtime, budget, preview: true, captureMethod, scalePreview); }
            catch { window.Dispose(); throw; }
        }
        if (_android is { CanRunMain: true })
        {
            var source = _android.PrepareCapture(_binding);
            return source.ReadFrozen().Facts.MuMuIndex is null
                ? new AndroidCaptureProcess(_instance, id, source, budget, preview: true)
                : new MuMuCaptureProcess(_instance, id, source, budget, preview: true);
        }
        throw new IOException("run_live_capture_backend_unavailable");
    }

    internal async Task CloseAsync()
    {
        _stopping.Cancel();
        if (_registration is not null) await _registration.CloseAsync(_stopTimeout + _stopTimeout).ConfigureAwait(false);
        await _capture.WaitAsync().ConfigureAwait(false);
        _capture.Release();
    }

    private static IOException Closed() => new("run_live_media_step_unavailable");
}

[SupportedOSPlatform("windows")]
internal static class ExecutionTargetPreview
{
    internal static ExecutionLiveMedia.Step? Open(ExecutionLiveMedia? owner, RuntimeInstance instance,
        AcceptedExecutionAdmission accepted, InstanceLease lease, StepWriterScope scope, Func<bool> unavailable, string kind) =>
        owner?.Register(accepted.Identity.SubjectId,
            new(instance.InstanceId, Guid.Parse(accepted.Prepared.Total.Plan.ReadWire().RunId),
                Guid.Parse(accepted.Prepared.Attempt.Plan.ReadWire().AttemptId)), () =>
            {
                if (unavailable() || !accepted.Root.IsActive || accepted.Prepared.TimeBudget.Read().Remaining == TimeSpan.Zero)
                    throw new UnauthorizedAccessException("run_media_grant_required");
                accepted.Prepared.RequireLive();
                var current = lease.PublishExecution(scope.VerifyReadOnly);
                if (current.IsDispatchClosed) throw new UnauthorizedAccessException("run_media_grant_required");
            }, _ => throw new PreviewUnavailableException(kind == "android"
                ? PreviewAvailability.EmulatorNotReady : PreviewAvailability.WaitingForGame),
            kind == "android" ? "emulator" : "pc_game");
}
