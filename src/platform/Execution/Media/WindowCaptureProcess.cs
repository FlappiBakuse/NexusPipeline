using System.Buffers.Binary;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Media;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Media;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
internal interface IExecutionCaptureProcess : IDisposable
{
    Task CaptureAsync(TimeSpan stopTimeout, CancellationToken cancellation);
    PreviewImage ReadLiveFrame();
    IReadOnlyList<CapturePngSpool> ReadFrames();
}

[SupportedOSPlatform("windows")]
internal abstract class CaptureProcess(ExecutionTimeBudget budget, Guid instance, Guid attempt, long timeout) : IExecutionCaptureProcess
{
    private bool _attempted, _captured;

    protected abstract OwnedWorkerIdentity Start(OwnedWorkerJob job, OwnedProcessOutput output, CancellationToken token);
    protected abstract Task ReceiveAsync(OwnedWorkerJob job, OwnedWorkerIdentity root, OwnedProcessOutput output,
        TimeSpan stopTimeout, CancellationToken token);
    protected abstract IReadOnlyList<CapturePngSpool> Frames();
    protected virtual ValueTask ReadyAsync(CancellationToken token) => ValueTask.CompletedTask;
    protected virtual bool KernelIdentityOnly => false;

    public async Task CaptureAsync(TimeSpan stopTimeout, CancellationToken cancellation)
    {
        if (_attempted) throw new IOException("execution_capture_already_started");
        _attempted = true;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var remaining = budget.Limit(TimeSpan.FromMilliseconds(timeout));
        if (remaining <= TimeSpan.Zero) return;
        deadline.CancelAfter(remaining);
        using var job = new OwnedWorkerJob(kernelIdentityOnly: KernelIdentityOnly);
        using var output = new OwnedProcessOutput(redirectInput: true);
        job.ObserveProcessIdentities(_ => { }, null);
        Task? io = null;
        try
        {
            await ReadyAsync(deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            var root = Start(job, output, deadline.Token);
            if (root.InstanceId != instance || root.AttemptId != attempt) throw new IOException("execution_capture_native_root_unbound");
            var receive = ReceiveAsync(job, root, output, stopTimeout, deadline.Token);
            var drain = DrainErrorAsync(output.StandardError, deadline.Token);
            io = Task.WhenAll(receive, drain);
            var exited = job.AwaitRootAsync(root, remaining, deadline.Token);
            var first = await Task.WhenAny(receive, drain, exited).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            await io.WaitAsync(deadline.Token).ConfigureAwait(false);
            _captured = await exited.ConfigureAwait(false) == 0 && !deadline.IsCancellationRequested;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or JsonException) { }
        finally
        {
            deadline.Cancel();
            if (!await job.StopAsync(stopTimeout).ConfigureAwait(false)) throw new IOException("execution_capture_stop_unconfirmed");
            output.Dispose();
            if (io is not null)
                try { await io.WaitAsync(stopTimeout).ConfigureAwait(false); }
                catch (Exception error) when (error is IOException or ObjectDisposedException or OperationCanceledException or JsonException) { }
        }
    }

    public IReadOnlyList<CapturePngSpool> ReadFrames()
    {
        if (!_captured) throw new IOException("execution_capture_unavailable");
        var frames = Frames();
        foreach (var frame in frames) frame.VerifyFrame();
        return frames;
    }

    public PreviewImage ReadLiveFrame() => ReadFrames()[0].ReadLiveFrame();

    private static async Task DrainErrorAsync(Stream stream, CancellationToken token)
    {
        var buffer = new byte[4096];
        long bytes = 0;
        int count;
        while ((count = await stream.ReadAsync(buffer, token).ConfigureAwait(false)) != 0)
            if ((bytes += count) > 65536) throw new IOException("execution_capture_error_byte_limit");
    }

    public abstract void Dispose();
}

[SupportedOSPlatform("windows")]
internal sealed class WindowCaptureProcess : CaptureProcess
{
    private readonly PreparedPcWindow _window;
    private readonly ExecutionPlanCaptureRuntime _runtime;
    private readonly WindowCaptureRequest _request;
    private readonly CapturePngSpool? _png;
    private readonly CaptureBatchSpool? _batch;
    protected override bool KernelIdentityOnly => true;

    internal WindowCaptureProcess(RuntimeInstance instance, Guid id, PreparedPcWindow window, ExecutionPlanCaptureRuntime runtime,
        ExecutionTimeBudget budget, bool preview, string captureMethod, bool scalePreview)
        : base(budget, instance.InstanceId, window.Facts.AttemptId, preview ? ExecutionCaptureInputs.TimeoutMilliseconds : runtime.TimeoutMilliseconds)
    {
        _window = window; _runtime = runtime;
        var facts = window.Facts;
        var count = preview ? 1 : checked((int)runtime.MaximumFramesPerStep);
        var (width, height) = scalePreview ? WindowCaptureWorker.PreviewDimensions(facts.Width, facts.Height) : (facts.Width, facts.Height);
        _request = new(WindowCaptureRequest.CurrentFormat, WindowCaptureRequest.CurrentVersion,
            id, facts.InstanceId, facts.AttemptId, facts.Process, facts.WindowHandle)
        {
            CaptureMethod = captureMethod == "printWindow" ? null : captureMethod, Preview = scalePreview,
            FrameCount = count == 1 ? null : count
        };
        if (count == 1) _png = preview ? new(id, width, height) : new(instance, id, width, height);
        else _batch = new(instance, id, width, height, count);
    }

    protected override OwnedWorkerIdentity Start(OwnedWorkerJob job, OwnedProcessOutput output, CancellationToken token) =>
        _window.Use(_ => job.StartFrozen(_runtime.Broker.Path, ["--window-capture-worker"],
            Path.GetDirectoryName(_runtime.Broker.Path)!, _request.InstanceId, _request.AttemptId,
            _ => token.ThrowIfCancellationRequested(), output, CommandLineSyntax.ArgumentVector, null, false));

    protected override Task ReceiveAsync(OwnedWorkerJob job, OwnedWorkerIdentity root, OwnedProcessOutput output,
        TimeSpan stopTimeout, CancellationToken token) =>
        Task.WhenAll(SendAsync(output, token), _batch is not null ? _batch.ReadOutputAsync(output.StandardOutput, token) :
            _png!.ReadOutputAsync(output.StandardOutput, token));

    private async Task SendAsync(OwnedProcessOutput output, CancellationToken token)
    {
        try
        {
            var request = JsonSerializer.SerializeToUtf8Bytes(_request, WindowCaptureWorker.Options);
            await output.StandardInput.WriteAsync(request, token).ConfigureAwait(false);
            await output.StandardInput.FlushAsync(token).ConfigureAwait(false);
        }
        finally { output.CompleteInput(); }
    }

    protected override IReadOnlyList<CapturePngSpool> Frames() =>
        _window.Use<IReadOnlyList<CapturePngSpool>>(_ => _batch is not null ? _batch.Frames() : [_png!]);

    public override void Dispose() { _png?.Dispose(); _batch?.Dispose(); _window.Dispose(); }
}

[SupportedOSPlatform("windows")]
internal sealed class AndroidCaptureProcess(RuntimeInstance instance, Guid id, PreparedCaptureContext source,
    ExecutionTimeBudget budget, bool preview)
    : CaptureProcess(budget, instance.InstanceId, source.Primary.AttemptId, ExecutionCaptureInputs.TimeoutMilliseconds)
{
    private readonly CapturePngSpool _png = preview ? new(id, null, null) : new(instance, id);
    protected override ValueTask ReadyAsync(CancellationToken token) => source.RequireCurrentAsync(token);

    protected override OwnedWorkerIdentity Start(OwnedWorkerJob job, OwnedProcessOutput output, CancellationToken token)
    {
        var (_, tool, arguments) = source.ReadFrozen();
        return job.StartFrozen(tool.Path, arguments, Path.GetDirectoryName(tool.Path)!, instance.InstanceId, source.Primary.AttemptId,
            _ => token.ThrowIfCancellationRequested(), output, CommandLineSyntax.ArgumentVector, null, false);
    }

    protected override Task ReceiveAsync(OwnedWorkerJob job, OwnedWorkerIdentity root, OwnedProcessOutput output,
        TimeSpan stopTimeout, CancellationToken token)
    {
        output.CompleteInput();
        return _png.ReadOutputAsync(output.StandardOutput, token);
    }

    protected override IReadOnlyList<CapturePngSpool> Frames() => source.Use<IReadOnlyList<CapturePngSpool>>(_ => [_png]);
    public override void Dispose() => _png.Dispose();
}

[SupportedOSPlatform("windows")]
internal sealed class MuMuCaptureProcess(RuntimeInstance instance, Guid id, PreparedCaptureContext source,
    ExecutionTimeBudget budget, bool preview)
    : CaptureProcess(budget, instance.InstanceId, source.Primary.AttemptId, ExecutionCaptureInputs.TimeoutMilliseconds)
{
    private readonly CapturePngSpool _png = preview ? new(id, null, null) : new(instance, id);
    private MuMuCaptureClient? _client;

    protected override OwnedWorkerIdentity Start(OwnedWorkerJob job, OwnedProcessOutput output, CancellationToken token)
    {
        var (_, broker, _, tool) = source.ReadMuMuFrozen();
        if (tool is null) throw new IOException("execution_capture_tool_unconfigured");
        return job.StartFrozen(broker.Path, ["--mumu-capture-worker"], Path.GetDirectoryName(broker.Path)!,
            instance.InstanceId, source.Primary.AttemptId, _ => token.ThrowIfCancellationRequested(),
            output, CommandLineSyntax.ArgumentVector, null, false);
    }

    protected override async Task ReceiveAsync(OwnedWorkerJob job, OwnedWorkerIdentity root, OwnedProcessOutput output,
        TimeSpan stopTimeout, CancellationToken token)
    {
        var (facts, _, manager, tool) = source.ReadMuMuFrozen();
        var binding = new ExecutionCaptureBinding(source.Primary, id, source.Primary.PlanDigest, job.Name);
        var identity = new ProcessIdentity(root.ProcessId, root.CreatedAtUtc, root.ImagePath, root.ImageSha256, root.UserSid, root.IsElevated);
        var request = new MuMuCaptureRequest(MuMuCaptureProtocol.RequestFormat, 1, binding, identity, manager, tool!,
            facts.MuMuIndex!.Value, facts.Endpoint, ExecutionCaptureInputs.TimeoutMilliseconds,
            Math.Clamp((int)stopTimeout.TotalMilliseconds, 1, 60000));
        _client = new(job, request, _png);
        var result = await _client.RunAsync(output.StandardOutput, output.StandardInput, (child, write, cancellation) =>
        {
            child.RequireAwaitingMember(job);
            return write(cancellation);
        }, token).ConfigureAwait(false);
        output.CompleteInput();
        if (result.Outcome != "completed" || await output.StandardOutput.ReadAsync(new byte[1], token).ConfigureAwait(false) != 0)
            throw MuMuCaptureProtocol.Invalid();
    }

    protected override IReadOnlyList<CapturePngSpool> Frames() => source.Use<IReadOnlyList<CapturePngSpool>>(_ => [_png]);
    public override void Dispose() { _client?.Dispose(); _png.Dispose(); }
}

internal sealed class CaptureBatchSpool(RuntimeInstance instance, Guid captureId, int width, int height, int count) : IDisposable
{
    private readonly List<CapturePngSpool> _spools = [];
    private bool _readStarted, _complete;

    internal async Task ReadOutputAsync(Stream output, CancellationToken cancellation)
    {
        if (_readStarted || count is < 2 or > ExecutionCaptureInputs.MaximumBatchFrames ||
            width is < 1 or > 8192 || height is < 1 or > 8192 || (long)width * height > 33_554_432)
            throw new IOException("capture_frame_batch_invalid");
        _readStarted = true; long total = 0;
        try
        {
            for (var index = 0; index < count; index++)
            {
                var header = new byte[40];
                await output.ReadExactlyAsync(header, cancellation).ConfigureAwait(false);
                var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(36));
                if (!header.AsSpan(0, 8).SequenceEqual(WindowCaptureWorker.BatchPrefix) || new Guid(header.AsSpan(8, 16)) != captureId ||
                    BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(24)) != index ||
                    BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(28)) != width ||
                    BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(32)) != height ||
                    length < 57 || length > ExecutionCaptureInputs.MaximumPngBytes ||
                    checked(total + length) > ExecutionCaptureInputs.MaximumBatchBytes)
                    throw new IOException("capture_frame_batch_invalid");
                total += length;
                var frameId = CaptureFramePolicy.FrameId(captureId, index);
                var spool = new CapturePngSpool(instance, frameId, width, height);
                _spools.Add(spool);
                await spool.ReadLengthAsync(output, length, cancellation).ConfigureAwait(false);
                spool.VerifyFrame();
            }
            if (await output.ReadAsync(new byte[1], cancellation).ConfigureAwait(false) != 0)
                throw new IOException("capture_frame_batch_trailing_bytes");
            _complete = true;
        }
        finally
        {
            if (!_complete) Dispose();
        }
    }

    internal IReadOnlyList<CapturePngSpool> Frames()
    {
        if (!_complete) throw new IOException("capture_frame_batch_incomplete");
        return _spools.AsReadOnly();
    }

    public void Dispose()
    {
        foreach (var spool in _spools) spool.Dispose();
        _spools.Clear();
    }
}

internal static class CaptureFramePolicy
{
    internal static Guid FrameId(Guid captureId, int index)
    {
        if (captureId == Guid.Empty || index is < 0 or >= ExecutionCaptureInputs.MaximumBatchFrames)
            throw new IOException("execution_capture_frame_batch_invalid");
        if (index == 0) return captureId;
        Span<byte> source = stackalloc byte[20];
        captureId.TryWriteBytes(source);
        BinaryPrimitives.WriteInt32LittleEndian(source[16..], index);
        var digest = SHA256.HashData(source);
        return new Guid(digest.AsSpan(0, 16));
    }

}
