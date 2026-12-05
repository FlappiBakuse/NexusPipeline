using System.Runtime.Versioning;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
internal sealed class AuxiliaryOutputCapture : IDisposable
{
    private readonly RawOutputRecorder _raw;
    private readonly OwnedProcessOutput _output = new();
    private readonly ProcessOutputCapture _capture;
    private readonly Task _lines;
    private bool _attempted, _disposed;
    private readonly string _startClosed, _collectionPending;

    internal AuxiliaryOutputCapture(RuntimeInstance instance, string path, StepEvidenceBinding binding, long remainingBytes,
        string startClosed, string collectionPending,
        BindingRawAllowance? bindingAllowance, LiveLogWriter? live)
    {
        _startClosed = startClosed; _collectionPending = collectionPending;
        _raw = new(instance, path, binding, maximumRecordedBytes: remainingBytes, bindingAllowance: bindingAllowance, live: live, baseline: null, decodeLines: false, observeLine: null, captureJudgementLog: false);
        _capture = new(_output, _raw, 128, 4096); _lines = DrainLinesAsync();
    }

    internal void Start(Action<OwnedProcessOutput> start)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_attempted) throw new IOException(_startClosed);
        _attempted = true;
        try { start(_output); }
        catch { _output.CloseUnstartedEnds(); throw; }
    }

    internal async Task<RawOutputReference> CollectAsync(TimeSpan timeout)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_attempted) _output.CloseUnstartedEnds();
        var drain = await _capture.DrainAsync(timeout).ConfigureAwait(false);
        if (drain.DeadlineExceeded) throw new IOException(_collectionPending);
        await _lines.ConfigureAwait(false);
        return await _raw.Completion.WaitAsync(timeout).ConfigureAwait(false);
    }

    private async Task DrainLinesAsync()
    { await foreach (var _ in _capture.Lines.ReadAllAsync().ConfigureAwait(false)) { } }

    public void Dispose()
    {
        if (_disposed) return;
        if (!_capture.Completion.IsCompleted || !_lines.IsCompleted || !_raw.Completion.IsCompleted)
            throw new IOException(_collectionPending);
        _raw.Dispose(); _output.Dispose(); _disposed = true;
    }
}
