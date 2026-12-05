using System.Collections.Immutable;
using System.Threading.Channels;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed class RawOutputRecorder : IOutputByteSink, IDisposable
{
    private abstract record Work;
    private sealed record Data(long Offset, ProcessOutputSource Source, byte[] Bytes, int? FileId, long? FileOffset) : Work;
    private sealed record Barrier(Header Header, TaskCompletionSource<RawOutputReference> Result) : Work;
    private sealed record Header(long Observed, long? OutOffset, long? OutOrder, long? ErrorOffset, long? ErrorOrder,
        string? Failure, bool Final, ImmutableArray<FileLogEpoch> Files, bool FilesComplete);
    private readonly object _gate = new();
    private readonly RuntimeInstance _instance;
    private readonly string _logPath;
    private readonly LiveLogWriter? _live;
    private readonly StepEvidenceBinding _binding;
    private readonly long _maximumRecordedBytes;
    private readonly BindingRawAllowance? _bindingAllowance;
    private readonly Guid _segmentId = Guid.NewGuid();
    private readonly Channel<Work> _queue = Channel.CreateBounded<Work>(new BoundedChannelOptions(128)
        { SingleReader = true, FullMode = BoundedChannelFullMode.Wait, AllowSynchronousContinuations = false });
    private readonly TaskCompletionSource<RawOutputReference> _final = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _observed, _order, _accepted;
    private int _queuedData;
    private Task<RawOutputReference>? _pendingSnapshot;
    private long? _outOffset, _outOrder, _errorOffset, _errorOrder;
    private bool _outClosed, _errorClosed;
    private string? _failure;
    private Header? _finalHeader;
    private readonly FileLogBaselineReference? _baseline;
    private readonly List<FileLogEpoch> _files = [];
    private bool _filesComplete;
    private readonly ExecutionOutputDecoder? _decoder;
    private readonly JudgementLogTail? _judgementLog;
    private readonly Channel<byte> _changes = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite, AllowSynchronousContinuations = false });
    internal ChannelReader<byte> Changes => _changes.Reader;
    internal long JudgementBytes { get { lock (_gate) return _judgementBytes; } }
    private long _judgementBytes;
    private long _fileMetadataBytes;
    internal Task<RawOutputReference> Completion => _final.Task;

    internal RawOutputRecorder(RuntimeInstance instance, string logPath, StepEvidenceBinding binding, FileLogBaselineReference? baseline, bool decodeLines, long maximumRecordedBytes, BindingRawAllowance? bindingAllowance, LiveLogWriter? live,
        Action<string>? observeLine, bool captureJudgementLog)
    {
        if (maximumRecordedBytes is < 0 or > RawOutputCodec.MaximumRecordedBytes) throw new ArgumentOutOfRangeException(nameof(maximumRecordedBytes));
        _maximumRecordedBytes = maximumRecordedBytes; _bindingAllowance = bindingAllowance; _live = live;
        _instance = instance; _logPath = logPath; _binding = binding; _baseline = baseline; _filesComplete = baseline is null;
        _judgementLog = captureJudgementLog ? new() : null;
        _decoder = !decodeLines ? null : new(baseline is not null, line =>
        {
            // Matching is synchronous and pure; only persistence notifications may coalesce.
            _judgementLog?.AppendLine(line);
            observeLine?.Invoke(line); _changes.Writer.TryWrite(0);
        }, reason => _failure ??= reason, null);
        _ = Task.Run(RecordAsync);
    }

    internal (string Text, bool Truncated) ReadJudgementLog()
    {
        lock (_gate)
        {
            if (_judgementLog is null || _failure is not null) throw new IOException("execution_judgement_log_unverified");
            return (_judgementLog.Text(), _judgementLog.IsTruncated);
        }
    }

    public bool TryWrite(ProcessOutputSource source, ReadOnlySpan<byte> bytes)
    {
        lock (_gate)
        {
            if (!Enum.IsDefined(source) || bytes.Length is < 1 or > 8192 ||
                (source == ProcessOutputSource.StandardOutput ? _outClosed : _errorClosed))
                throw new ArgumentException("execution_output_frame_invalid");
            return WriteCore(source, bytes, null, null);
        }
    }

    private bool WriteCore(ProcessOutputSource source, ReadOnlySpan<byte> bytes, int? fileId, long? fileOffset)
    {
            var offset = _observed; _order++;
            if (bytes.Length > RawOutputCodec.MaximumObservedBytes - _observed)
            { _failure ??= "execution_output_observed_limit"; return false; }
            _observed += bytes.Length;
            if (_accepted + bytes.Length > _maximumRecordedBytes)
            { _failure ??= "execution_output_record_limit"; return false; }
            // Reserve one bounded queue slot for collection even when the byte producer outruns the sequential writer.
            if (Volatile.Read(ref _queuedData) >= 127)
            { _failure ??= "execution_output_queue_overflow"; return false; }
            if (_bindingAllowance is not null && !_bindingAllowance.TryRecord(bytes.Length))
            { _failure ??= "execution_binding_output_limit"; return false; }
            var copy = bytes.ToArray();
            Interlocked.Increment(ref _queuedData);
            if (!_queue.Writer.TryWrite(new Data(offset, source, copy, fileId, fileOffset)))
            {
                Interlocked.Decrement(ref _queuedData);
                _bindingAllowance?.ReleaseUnrecorded(bytes.Length);
                _failure ??= "execution_output_queue_overflow"; return false;
            }
            _accepted += bytes.Length;
            _live?.Write(offset, source, bytes, fileId, fileOffset);
            if ((_baseline is not null) == fileId.HasValue) _judgementBytes += bytes.Length;
            _decoder?.Write(fileId ?? (source == ProcessOutputSource.StandardOutput ? -2 : -1), bytes, false, true);
            return true;
    }

    internal int OpenFile(FileLogEpoch epoch)
    {
        lock (_gate)
        {
            if (_baseline is null || _filesComplete || _files.Count == RawOutputCodec.MaximumFileEpochs)
                throw new IOException("execution_log_epoch_limit");
            var size = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(epoch with
                { Id = 255, EndOffset = RawOutputCodec.MaximumObservedBytes, EndOrder = RawOutputCodec.MaximumObservedBytes + 514 }).Length + 128;
            if (_fileMetadataBytes + size > Serialization.StrictJson.MaximumBytes - RawOutputCodec.MaximumParts * 320 - 8192)
                throw new IOException("execution_log_metadata_limit");
            _fileMetadataBytes += size;
            var id = _files.Count; _files.Add(epoch with { Id = id }); return id;
        }
    }

    internal bool WriteFile(int id, long offset, ReadOnlySpan<byte> bytes)
    {
        lock (_gate)
        {
            if (id < 0 || id >= _files.Count || _files[id].EndOffset is not null || bytes.Length is < 1 or > 8192)
                throw new IOException("execution_log_epoch_closed");
            return WriteCore(ProcessOutputSource.StandardOutput, bytes, id, offset);
        }
    }

    internal void EndFile(int id, bool flushPartial)
    {
        lock (_gate)
        {
            if (_files[id].EndOffset is not null) return;
            _files[id] = _files[id] with { EndOffset = _observed, EndOrder = ++_order, FlushPartial = flushPartial };
            _decoder?.Write(id, [], true, flushPartial);
        }
    }

    internal void CompleteFiles(string? failure)
    {
        lock (_gate)
        {
            _failure ??= failure;
            foreach (var file in _files.ToArray()) EndFile(file.Id, failure is null);
            _filesComplete = true; TryComplete();
        }
    }

    internal void FailFiles(string reason) { lock (_gate) _failure ??= reason; }

    public void Complete(ProcessOutputSource source, bool reachedEof)
    {
        lock (_gate)
        {
            if (!Enum.IsDefined(source) || (source == ProcessOutputSource.StandardOutput ? _outClosed : _errorClosed))
                throw new ArgumentException("execution_output_end_invalid");
            _order++;
            if (source == ProcessOutputSource.StandardOutput)
            { _outClosed = true; if (reachedEof) { _outOffset = _observed; _outOrder = _order; } }
            else { _errorClosed = true; if (reachedEof) { _errorOffset = _observed; _errorOrder = _order; } }
            if (!reachedEof) _failure ??= "process_output_read_failed";
            _decoder?.Write(source == ProcessOutputSource.StandardOutput ? -2 : -1, [], true, true);
            TryComplete();
        }
    }

    internal Task<RawOutputReference> SnapshotAsync()
    {
        lock (_gate)
        {
            if (_finalHeader is not null) return Completion;
            if (_pendingSnapshot is { IsCompleted: false }) return _pendingSnapshot;
            var result = new TaskCompletionSource<RawOutputReference>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!_queue.Writer.TryWrite(new Barrier(Snapshot(false), result)))
                return Completion;
            return _pendingSnapshot = result.Task;
        }
    }

    private void TryComplete()
    {
        if (!_outClosed || !_errorClosed || !_filesComplete || _finalHeader is not null) return;
        _finalHeader = Snapshot(true); _queue.Writer.TryComplete(); _changes.Writer.TryComplete();
    }

    private Header Snapshot(bool final) => new(_observed, _outOffset, _outOrder, _errorOffset, _errorOrder, _failure, final, _files.ToImmutableArray(), _filesComplete);

    private async Task RecordAsync()
    {
        try
        {
            var relative = Path.GetRelativePath(_instance.RuntimeRoot, _logPath).Replace('\\', '/');
            var path = RunLogFile.PathFor(_instance, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var log = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 65536);
            using var metadata = new FileStream(RunLogFile.MetadataPath(path), FileMode.Append, FileAccess.Write, FileShare.Read, 65536);
            var logStart = log.Position;
            var metadataStart = metadata.Position;
            RunLogFile.Append(metadata, new(logStart, "start", Binding: _binding, Segment: _segmentId, Observed: 0L, Source: default, Epoch: default, FileOffset: default, File: null, Completeness: null));
            var publishedEpochs = new Dictionary<int, FileLogEpoch>();
            var partCount = 0;
            var bytesInPart = 0;
            Data? previous = null;
            string? storageFailure = null;
            await foreach (var work in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
            {
                if (work is Data data)
                {
                    Interlocked.Decrement(ref _queuedData);
                    if (storageFailure is not null) continue;
                    var changed = previous is null || data.Source != previous.Source || data.FileId != previous.FileId ||
                        data.Offset != previous.Offset + previous.Bytes.Length ||
                        data.FileOffset != previous.FileOffset + previous.Bytes.Length;
                    var needed = changed || bytesInPart + data.Bytes.Length > 65536 || bytesInPart == 0;
                    if (needed && (partCount == RawOutputCodec.MaximumParts || _bindingAllowance?.TryRecordPart() == false))
                    {
                        storageFailure = "execution_output_part_limit";
                        continue;
                    }
                    if (changed)
                    {
                        RunLogFile.Append(metadata, new(log.Position, "source", data.Offset, data.Source, data.FileId, data.FileOffset, null, null, default, null));
                        bytesInPart = 0;
                    }
                    if (needed) { partCount++; bytesInPart = 0; }
                    bytesInPart = (bytesInPart + data.Bytes.Length) % 65536;
                    log.Write(data.Bytes);
                    previous = data;
                }
                else if (work is Barrier barrier)
                {
                    try { barrier.Result.SetResult(Seal(barrier.Header)); }
                    catch (Exception error) { barrier.Result.SetException(error); }
                }
            }
            Header header;
            lock (_gate) header = _finalHeader ?? throw new IOException("execution_output_end_missing");
            var artifact = Seal(header);
            var complete = header.OutOffset is not null && header.ErrorOffset is not null &&
                header.FilesComplete && header.Observed == artifact.LogEnd - artifact.LogStart && artifact.FailureCode is null;
            log.Dispose();
            metadata.Dispose();
            _live?.Complete(complete, complete ? null : "run_log_original_incomplete");
            _final.SetResult(artifact);

            RawOutputReference Seal(Header header)
            {
                foreach (var epoch in header.Files)
                {
                    if (publishedEpochs.GetValueOrDefault(epoch.Id) == epoch) continue;
                    RunLogFile.Append(metadata, new(log.Position, "file", Epoch: epoch.Id, File: epoch, Observed: 0L, Source: default, FileOffset: default, Binding: null, Segment: default, Completeness: null));
                    publishedEpochs[epoch.Id] = epoch;
                }
                var fault = header.Failure ?? storageFailure;
                if (header.Final)
                    RunLogFile.Append(metadata, new(log.Position, "end", header.Observed,
                        Completeness: fault is null && header.OutOffset is not null && header.ErrorOffset is not null && header.FilesComplete
                            ? "complete" : "partial", Source: default, Epoch: default, FileOffset: default, File: null, Binding: null, Segment: default));
                log.Flush();
                metadata.Flush();
                return new(relative, _segmentId, logStart, log.Position, metadataStart, metadata.Position, header.Observed,
                    header.OutOffset, header.OutOrder, header.ErrorOffset, header.ErrorOrder, header.Final, header.FilesComplete, fault, _baseline);
            }
        }
        catch (Exception error)
        {
            lock (_gate) { _failure ??= "execution_output_storage_failed"; _queue.Writer.TryComplete(error); }
            while (_queue.Reader.TryRead(out var pending))
            {
                if (pending is Barrier barrier) barrier.Result.TrySetException(error);
                else if (pending is Data) Interlocked.Decrement(ref _queuedData);
            }
            _live?.Complete(false, "run_log_storage_failed");
            _final.TrySetException(error);
            _changes.Writer.TryComplete();
        }
    }

    public void Dispose()
    {
        if (!Completion.IsCompleted) throw new IOException("execution_output_collection_pending");
        _live?.Dispose();
    }
}
