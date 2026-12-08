using System.Collections.Immutable;
using System.Threading.Channels;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Serialization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Globalization;
using NexusPipeline.Platform.Composition;

namespace NexusPipeline.Platform.Execution;

internal sealed class RawOutputRecorder : IOutputByteSink, IDisposable
{
    private readonly object _gate = new();
    private readonly FileStream _log, _metadata;
    private readonly string _relative;
    private readonly long _logStart, _metadataStart, _maximumRecordedBytes;
    private readonly Guid _segment = Guid.NewGuid();
    private readonly LiveLogWriter? _live;
    private readonly BindingRawAllowance? _bindingAllowance;
    private readonly bool _readsFiles;
    private readonly List<FileLogEpoch> _files = [];
    private readonly Dictionary<int, FileLogEpoch> _publishedFiles = [];
    private readonly ExecutionOutputDecoder? _decoder;
    private readonly JudgementLogTail? _judgementLog;
    private readonly Channel<byte> _changes = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
        { SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite });
    private readonly TaskCompletionSource<RawOutputReference> _final = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private (ProcessOutputSource Source, int? File, long? FileEnd, long End)? _last;
    private long _observed, _order, _judgementBytes;
    private long? _outOffset, _outOrder, _errorOffset, _errorOrder;
    private int _parts, _partBytes;
    private bool _outClosed, _errorClosed, _filesComplete;
    private string? _failure;

    internal ChannelReader<byte> Changes => _changes.Reader;
    internal long JudgementBytes { get { lock (_gate) return _judgementBytes; } }
    internal Task<RawOutputReference> Completion => _final.Task;

    internal RawOutputRecorder(RuntimeInstance instance, string logPath, StepEvidenceBinding binding, bool readsFiles,
        bool decodeLines, long maximumRecordedBytes, BindingRawAllowance? bindingAllowance, LiveLogWriter? live,
        Action<string>? observeLine, bool captureJudgementLog)
    {
        _maximumRecordedBytes = maximumRecordedBytes; _bindingAllowance = bindingAllowance; _live = live;
        _readsFiles = readsFiles; _filesComplete = !readsFiles;
        _judgementLog = captureJudgementLog ? new() : null;
        _decoder = !decodeLines ? null : new(readsFiles, line =>
        {
            _judgementLog?.AppendLine(line);
            observeLine?.Invoke(line); _changes.Writer.TryWrite(0);
        }, reason => _failure ??= reason, null);
        _relative = Path.GetRelativePath(instance.RuntimeRoot, logPath).Replace('\\', '/');
        var path = RunLogFile.PathFor(instance, _relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _log = new(path, FileMode.Append, FileAccess.Write, FileShare.Read, 65536);
        try
        {
            _metadata = new(RunLogFile.MetadataPath(path), FileMode.Append, FileAccess.Write, FileShare.Read, 65536);
            _logStart = _log.Position; _metadataStart = _metadata.Position;
            RunLogFile.Append(_metadata, new(_logStart, "start", 0, null, null, null, null, binding, _segment, null));
        }
        catch { _metadata?.Dispose(); _log.Dispose(); throw; }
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
            if (!Enum.IsDefined(source) || (source == ProcessOutputSource.StandardOutput ? _outClosed : _errorClosed))
                throw new ArgumentException("execution_output_frame_invalid");
            return Append(source, bytes, null, null);
        }
    }

    private bool Append(ProcessOutputSource source, ReadOnlySpan<byte> bytes, int? file, long? fileOffset)
    {
        if (bytes.Length is < 1 or > 8192) throw new ArgumentException("execution_output_frame_invalid");
        var offset = _observed; _order++;
        if (bytes.Length > RawOutputCodec.MaximumObservedBytes - _observed)
        { _failure ??= "execution_output_observed_limit"; return false; }
        _observed += bytes.Length;
        if (_log.Position - _logStart + bytes.Length > _maximumRecordedBytes)
        { _failure ??= "execution_output_record_limit"; return false; }
        var changed = _last != (source, file, fileOffset, offset);
        if (changed || _partBytes + bytes.Length > 65536 || _partBytes == 0)
        {
            if (_parts == RawOutputCodec.MaximumParts || _bindingAllowance?.TryRecordPart() == false)
            { _failure ??= "execution_output_part_limit"; return false; }
            _parts++; _partBytes = 0;
        }
        if (_bindingAllowance?.TryRecord(bytes.Length) == false)
        { _failure ??= "execution_binding_output_limit"; return false; }
        if (changed) RunLogFile.Append(_metadata, new(_log.Position, "source", offset, source, file, fileOffset, null, null, null, null));
        _log.Write(bytes);
        _partBytes = (_partBytes + bytes.Length) % 65536;
        _last = (source, file, fileOffset + bytes.Length, _observed);
        _live?.Write(offset, source, bytes, file, fileOffset);
        if (_readsFiles == file.HasValue) _judgementBytes += bytes.Length;
        _decoder?.Write(file ?? (source == ProcessOutputSource.StandardOutput ? -2 : -1), bytes, false, true);
        return true;
    }

    internal int OpenFile(FileLogEpoch epoch)
    {
        lock (_gate)
        {
            if (!_readsFiles || _filesComplete || _files.Count == RawOutputCodec.MaximumFileEpochs)
                throw new IOException("execution_log_epoch_limit");
            var id = _files.Count; _files.Add(epoch with { Id = id }); return id;
        }
    }

    internal bool WriteFile(int id, long offset, ReadOnlySpan<byte> bytes)
    {
        lock (_gate)
        {
            if (id < 0 || id >= _files.Count || _files[id].EndOffset is not null)
                throw new IOException("execution_log_epoch_closed");
            return Append(ProcessOutputSource.StandardOutput, bytes, id, offset);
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
            for (var id = 0; id < _files.Count; id++) EndFile(id, failure is null);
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
        lock (_gate) return Completion.IsCompleted ? Completion : Task.FromResult(Seal(final: false));
    }

    private RawOutputReference Seal(bool final)
    {
        foreach (var file in _files)
        {
            if (_publishedFiles.GetValueOrDefault(file.Id) == file) continue;
            RunLogFile.Append(_metadata, new(_log.Position, "file", 0, null, file.Id, null, file, null, null, null));
            _publishedFiles[file.Id] = file;
        }
        if (final) RunLogFile.Append(_metadata, new(_log.Position, "end", _observed, null, null, null, null, null, null,
            _failure is null && _outOffset is not null && _errorOffset is not null ? "complete" : "partial"));
        _log.Flush(); _metadata.Flush();
        return new(_relative, _segment, _logStart, _log.Position, _metadataStart, _metadata.Position, _observed,
            _outOffset, _outOrder, _errorOffset, _errorOrder, final, _filesComplete, _failure, _readsFiles);
    }

    private void TryComplete()
    {
        if (!_outClosed || !_errorClosed || !_filesComplete || Completion.IsCompleted) return;
        try
        {
            var segment = Seal(final: true);
            _log.Dispose(); _metadata.Dispose();
            _live?.Complete(_failure is null, _failure is null ? null : "run_log_original_incomplete");
            _final.SetResult(segment);
        }
        catch (Exception error)
        {
            _final.TrySetException(error);
            _live?.Complete(false, "run_log_storage_failed");
        }
        finally { _changes.Writer.TryComplete(); }
    }

    public void Dispose()
    {
        if (!Completion.IsCompleted) throw new IOException("execution_output_collection_pending");
        _log.Dispose(); _metadata.Dispose(); _live?.Dispose();
    }
}

internal sealed record RawOutputPart(long Offset, ProcessOutputSource Source, RunLogSliceFile Content)
{
    public int? FileSourceId { get; init; }
    public long? FileOffset { get; init; }
}
internal sealed record FileLogEpoch(int Id, int DeclarationIndex, string Path, PhysicalObjectIdentity Identity,
    PhysicalObjectIdentity ParentIdentity, DateTimeOffset SelectedAt, long StartOffset, string Reason,
    long? EndOffset, long? EndOrder, bool FlushPartial);
internal sealed record RawOutputManifest(StepEvidenceBinding Binding,
    bool IsFinal, long ObservedBytes, long DiscardedBytes, long? StandardOutputEofOffset, long? StandardOutputEndOrder,
    long? StandardErrorEofOffset, long? StandardErrorEndOrder, string? FailureCode, ImmutableArray<RawOutputPart> Parts)
{
    public bool ReadsFiles { get; init; }
    public ImmutableArray<FileLogEpoch> FileSources { get; init; } = [];
    public bool FilesComplete { get; init; } = true;
    internal bool IsComplete => IsFinal && StandardOutputEofOffset is not null && StandardErrorEofOffset is not null &&
        FilesComplete && DiscardedBytes == 0 && FailureCode is null;
}

internal static class RawOutputCodec
{
    internal const int MaximumParts = 4096;
    internal const int MaximumFileEpochs = 256;
    internal const int MaximumRecordedBytes = 64 * 1024 * 1024;
    internal const long MaximumObservedBytes = 1_099_511_627_776;
    internal static RawOutputManifest Read(RuntimePayloadStore blobs, StepEvidenceBinding expected, RawOutputReference reference)
        => ReadDirect(blobs.Instance, expected, reference);

    internal static RawOutputManifest ReadDirect(RuntimeInstance instance, StepEvidenceBinding expected, RawOutputReference reference)
    {
        _ = RunLogFile.PathFor(instance, reference.RelativePath);
        if (reference.LogStart < 0 || reference.LogEnd < reference.LogStart ||
            reference.LogEnd - reference.LogStart > MaximumRecordedBytes || reference.ObservedBytes < reference.LogEnd - reference.LogStart)
            throw Invalid();

        var parts = ImmutableArray.CreateBuilder<RawOutputPart>();
        var epochs = new SortedDictionary<int, FileLogEpoch>();
        RunLogBoundary? current = null;
        var lastOffset = reference.LogStart;
        var started = false;
        var sealedLog = false;
        foreach (var boundary in RunLogFile.ReadMetadata(instance, reference))
        {
            if (sealedLog || boundary.Offset < lastOffset || boundary.Offset > reference.LogEnd) throw Invalid();
            switch (boundary.Kind)
            {
                case "start" when !started && boundary.Offset == reference.LogStart && boundary.Binding == expected && boundary.Segment == reference.SegmentId:
                    started = true;
                    break;
                case "source" when started && boundary.Source is not null:
                    AddParts(boundary.Offset);
                    current = boundary;
                    break;
                case "file" when started && boundary.File is { } file && boundary.Epoch == file.Id:
                    epochs[file.Id] = file;
                    break;
                case "end" when started && reference.IsFinal && boundary.Offset == reference.LogEnd && boundary.Observed == reference.ObservedBytes:
                    sealedLog = true;
                    break;
                default:
                    throw Invalid();
            }
            lastOffset = boundary.Offset;
        }
        if (!started || sealedLog != reference.IsFinal) throw Invalid();
        AddParts(reference.LogEnd);
        var value = new RawOutputManifest(expected, reference.IsFinal, reference.ObservedBytes,
            reference.ObservedBytes - (reference.LogEnd - reference.LogStart), reference.StandardOutputEofOffset, reference.StandardOutputEndOrder,
            reference.StandardErrorEofOffset, reference.StandardErrorEndOrder, reference.FailureCode, parts.ToImmutable())
        { ReadsFiles = reference.ReadsFiles, FileSources = epochs.Values.ToImmutableArray(), FilesComplete = reference.FilesComplete };
        if (value.Parts.Sum(part => part.Content.SizeBytes) != value.ObservedBytes - value.DiscardedBytes ||
            value.FileSources.Length > MaximumFileEpochs || value.Parts.Any(part =>
                part.FileSourceId is { } file && !epochs.ContainsKey(file))) throw Invalid();
        return value;

        void AddParts(long end)
        {
            if (current is not { } source)
            {
                if (end != reference.LogStart) throw Invalid();
                return;
            }
            for (var offset = source.Offset; offset < end;)
            {
                if (parts.Count == MaximumParts) throw Invalid();
                var size = Math.Min(65536, end - offset);
                var delta = offset - source.Offset;
                parts.Add(new(source.Observed + delta, source.Source!.Value, new(reference.RelativePath, offset, size))
                    { FileSourceId = source.Epoch, FileOffset = source.FileOffset + delta });
                offset += size;
            }
        }
    }

    private static JsonException Invalid() => new("execution_raw_output_manifest_unrecognized");
}

internal static class RawOutputReplay
{
    internal static bool Read(RuntimePayloadStore blobs, RawOutputManifest manifest, Action<string> observe, bool includePartial,
        Action<int, string?>? observeSource)
    {
        var continuous = manifest.DiscardedBytes == 0 && manifest.FailureCode is null;
        var decoder = new ExecutionOutputDecoder(manifest.ReadsFiles, observe, _ => continuous = false, observeSource);
        var ends = Ends(manifest);
        var nextEnd = 0;
        using var input = manifest.Parts.IsEmpty ? null : RunLogFile.Open(blobs.Instance, manifest.Parts[0].Content.RelativePath);
        var buffer = manifest.Parts.IsEmpty ? [] : new byte[65536];
        foreach (var part in manifest.Parts)
        {
            var bytes = buffer.AsSpan(0, checked((int)part.Content.SizeBytes));
            input!.Position = part.Content.Offset;
            input.ReadExactly(bytes);
            var position = 0; var source = part.FileSourceId ?? (part.Source == Processes.ProcessOutputSource.StandardOutput ? -2 : -1);
            while (nextEnd < ends.Count && ends[nextEnd].Offset <= part.Offset + bytes.Length)
            {
                var end = ends[nextEnd++];
                var length = checked((int)Math.Clamp(end.Offset - part.Offset - position, 0, bytes.Length - position));
                if (continuous) decoder.Write(source, bytes.Slice(position, length), false, true); position += length;
                if (continuous) decoder.Write(end.Source, [], true, end.Flush);
            }
            if (continuous) decoder.Write(source, bytes[position..], false, true);
        }
        while (nextEnd < ends.Count)
        {
            var end = ends[nextEnd++]; if (continuous) decoder.Write(end.Source, [], true, end.Flush);
        }
        if (continuous && includePartial) decoder.FlushObservedTails();
        return continuous;
    }

    internal static List<(long Offset, long Order, int Source, bool Flush)> Ends(RawOutputManifest manifest)
    {
        var ends = new List<(long Offset, long Order, int Source, bool Flush)>();
        if (manifest.StandardOutputEofOffset is { } stdout) ends.Add((stdout, manifest.StandardOutputEndOrder!.Value, -2, true));
        if (manifest.StandardErrorEofOffset is { } stderr) ends.Add((stderr, manifest.StandardErrorEndOrder!.Value, -1, true));
        foreach (var source in manifest.FileSources)
            if (source.EndOffset is { } end) ends.Add((end, source.EndOrder!.Value, source.Id, source.FlushPartial));
        ends.Sort((left, right) => left.Offset != right.Offset ? left.Offset.CompareTo(right.Offset) : left.Order.CompareTo(right.Order));
        return ends;
    }
}

internal sealed class ExecutionOutputDecoder(bool files, Action<string> observe, Action<string> fail,
    Action<int, string?>? observeSource)
{
    private sealed class Source
    {
        internal readonly Decoder Decoder = new UTF8Encoding(false, true).GetDecoder();
        internal readonly StringBuilder Line = new();
        internal bool Invalid;
    }
    private readonly Dictionary<int, Source> _sources = [];
    private readonly char[] _characters = new char[8192];

    internal void Write(int id, ReadOnlySpan<byte> bytes, bool final, bool flushPartial)
    {
        if (files != (id >= 0) && observeSource is null) return;
        if (!_sources.TryGetValue(id, out var state)) _sources.Add(id, state = new());
        if (state.Invalid) return;
        if (final && !flushPartial) { _sources.Remove(id); return; }
        try
        {
            var position = 0; bool completed;
            do
            {
                state.Decoder.Convert(bytes[position..], _characters, final, out var used, out var count, out completed);
                position += used;
                foreach (var character in _characters.AsSpan(0, count))
                {
                    if (character == '\n') Finish(id, state);
                    else if (state.Line.Length == 4096) { Reject(id, state, "execution_output_line_exceeded"); return; }
                    else state.Line.Append(character);
                }
                if (!completed && used == 0 && count == 0) throw new IOException("execution_output_decoder_stalled");
            } while (!completed);
            if (final && state.Line.Length != 0) Finish(id, state);
        }
        catch (DecoderFallbackException) { Reject(id, state, "execution_output_encoding_invalid"); }
    }

    private void Reject(int id, Source state, string reason)
    {
        state.Invalid = true;
        if (files == (id >= 0)) fail(reason);
        else observeSource?.Invoke(id, null);
    }

    private void Finish(int id, Source state)
    {
        var text = state.Line.ToString(); state.Line.Clear();
        var line = text.EndsWith('\r') ? text[..^1] : text;
        if (files == (id >= 0)) observe(line);
        observeSource?.Invoke(id, line);
    }

    internal void FlushObservedTails()
    {
        foreach (var source in _sources.Keys.ToArray()) Write(source, [], final: true, flushPartial: true);
    }
}

internal sealed record RawOutputReference(string RelativePath, Guid SegmentId,
    long LogStart, long LogEnd, long MetadataStart, long MetadataEnd, long ObservedBytes,
    long? StandardOutputEofOffset, long? StandardOutputEndOrder, long? StandardErrorEofOffset, long? StandardErrorEndOrder,
    bool IsFinal, bool FilesComplete, string? FailureCode, bool ReadsFiles);

internal sealed record RunLogBoundary(long Offset, string Kind, long Observed,
    ProcessOutputSource? Source, int? Epoch, long? FileOffset,
    FileLogEpoch? File, StepEvidenceBinding? Binding, Guid? Segment, string? Completeness);

internal sealed record RunLogSliceFile(string RelativePath, long Offset, long SizeBytes);

internal static class RunLogFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase, false) }
    };

    internal static void Append(FileStream stream, RunLogBoundary boundary)
    {
        JsonSerializer.Serialize(stream, boundary, Json);
        stream.WriteByte((byte)'\n');
    }

    internal static string PathFor(RuntimeInstance instance, string relative)
    {
        var parts = relative.Split('/');
        if (parts is not ["data", "logs", "runs", var date, var folder, var file] ||
            !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            !RuntimeFileNames.IsLeaf(folder) || !RuntimeFileNames.IsLeaf(file) || !file.EndsWith(".log", StringComparison.Ordinal))
            throw Invalid();
        return PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(new RuntimeLayout(instance).RunLogs, date, folder, file));
    }

    internal static FileStream Open(RuntimeInstance instance, string relative) => new(PathFor(instance, relative),
        FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);

    internal static FileStream OpenMetadata(RuntimeInstance instance, string relative) => new(MetadataPath(PathFor(instance, relative)),
        FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);

    internal static string MetadataPath(string log) => Path.ChangeExtension(log, ".meta.jsonl");

    internal static void RequireAvailable(RuntimeInstance instance, RawOutputReference reference)
    {
        using var input = Open(instance, reference.RelativePath);
        if (reference.LogEnd > input.Length) throw Invalid();
    }

    internal static byte[] Read(RuntimeInstance instance, RunLogSliceFile slice, int? tailBytes)
    {
        using var input = Open(instance, slice.RelativePath);
        return Read(input, slice, tailBytes);
    }

    internal static byte[] Read(FileStream input, RunLogSliceFile slice, int? tailBytes)
    {
        var count = (int)Math.Min(slice.SizeBytes, tailBytes ?? 65536);
        input.Position = checked(slice.Offset + slice.SizeBytes - count);
        var bytes = new byte[count];
        input.ReadExactly(bytes);
        return bytes;
    }

    internal static IEnumerable<RunLogBoundary> ReadMetadata(RuntimeInstance instance, RawOutputReference reference)
    {
        using var input = OpenMetadata(instance, reference.RelativePath);
        if (reference.MetadataStart < 0 || reference.MetadataEnd <= reference.MetadataStart ||
            reference.MetadataEnd > input.Length || reference.MetadataEnd - reference.MetadataStart > 4 * 1024 * 1024)
            throw Invalid();
        input.Position = reference.MetadataStart;
        var bytes = new byte[(int)(reference.MetadataEnd - reference.MetadataStart)];
        input.ReadExactly(bytes);
        if (bytes[^1] != (byte)'\n') throw Invalid();
        using var lines = new StringReader(new UTF8Encoding(false, true).GetString(bytes));
        while (lines.ReadLine() is { } line)
            yield return JsonSerializer.Deserialize<RunLogBoundary>(line, Json) ?? throw Invalid();
    }

    internal static IOException Invalid() => new("execution_direct_log_unbound");
}
