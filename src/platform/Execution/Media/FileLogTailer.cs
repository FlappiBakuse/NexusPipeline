using System.Buffers;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Threading.Channels;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using System.Globalization;
using System.Text;
using NexusPipeline.Extensibility.Protocol;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
internal sealed class FileLogTailer : IDisposable
{
    private sealed class LogCursor(string path, PhysicalObjectIdentity identity, PhysicalObjectIdentity parent, FileStream stream)
    {
        internal readonly string Path = path;
        internal readonly PhysicalObjectIdentity Identity = identity, Parent = parent;
        internal readonly FileStream Stream = stream;
        internal long Offset, CheckpointOffset;
        internal long LastSample;
        internal byte[] Checkpoint = [];
        internal DateTime LastWriteTimeUtc;
        internal bool Sampled;
        internal int Epoch;
        internal int Declaration;
    }

    private const int CheckpointBytes = 65536;
    private readonly record struct Baseline(long Length, long CheckpointOffset, byte[] Checkpoint);
    private readonly Dictionary<(int Declaration, PhysicalObjectIdentity Identity), Baseline> _baseline = [];
    private readonly List<(int DeclarationIndex, string AncestorPath)> _scopes = [];
    private readonly IReadOnlyList<ExecutionLogSelector> _selectors;
    private readonly RawOutputRecorder _raw;
    private readonly ExecutionOutputActivity _activity;
    private readonly Dictionary<(int Declaration, PhysicalObjectIdentity Identity), LogCursor> _open = [];
    private readonly List<IDisposable> _held = [];
    private readonly List<FileSystemWatcher> _watchers = [];
    private readonly Channel<byte> _changes = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite
    });
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private static readonly TimeSpan SampleInterval = TimeSpan.FromMilliseconds(500);
    private Task? _loop;
    private long _lastSample;
    private int _rescan;
    private bool _finished;
    private string? _failure;

    internal FileLogTailer(IReadOnlyList<ExecutionLogSelector> selectors, RawOutputRecorder raw, ExecutionOutputActivity activity)
    {
        _raw = raw; _activity = activity; _selectors = selectors;
        try
        {
            long checkpointBytes = 0;
            foreach (var selector in selectors)
            {
                var declaration = checked((int)selector.Target.DeclarationIndex);
                var ancestor = selector.Target.Selector == "file" ? Path.GetDirectoryName(selector.Target.ScopePath)! : selector.Target.ScopePath;
                while (FileLogCandidates.Attributes(ancestor) is null)
                    ancestor = Path.GetDirectoryName(ancestor) ?? throw new IOException("execution_log_scope_missing");
                _held.Add(StableDirectoryLease.Acquire(ancestor));
                _scopes.Add((declaration, ancestor));
                foreach (var path in FileLogCandidates.Baseline(selector))
                {
                    if (_baseline.Count == ExecutionLogSelectors.MaximumCandidates) throw new IOException("execution_log_candidate_limit");
                    using var input = Open(path);
                    var length = input.Length;
                    var offset = Math.Max(0, length - CheckpointBytes);
                    checkpointBytes += length - offset;
                    if (checkpointBytes > 4 * 1024 * 1024) throw new IOException("execution_log_checkpoint_limit");
                    var checkpoint = new byte[checked((int)(length - offset))];
                    input.Position = offset;
                    input.ReadExactly(checkpoint);
                    _baseline[(declaration, PhysicalObjectIdentity.Read(input.SafeFileHandle))] = new(length, offset, checkpoint);
                }
            }
        }
        catch { foreach (var handle in _held) handle.Dispose(); throw; }
    }

    internal void Start()
    {
        if (_loop is not null || _finished) throw new IOException("execution_log_capture_already_started");
        foreach (var group in _scopes.GroupBy(scope => scope.AncestorPath, StringComparer.OrdinalIgnoreCase))
        {
            var watcher = new FileSystemWatcher(group.Key)
            {
                IncludeSubdirectories = group.Any(scope => Path.GetRelativePath(scope.AncestorPath,
                    _selectors[scope.DeclarationIndex].Expand(DateTimeOffset.UnixEpoch)).Contains(Path.DirectorySeparatorChar)),
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite
            };
            _watchers.Add(watcher);
            watcher.Created += SignalChanged;
            watcher.Changed += SignalChanged;
            watcher.Deleted += SignalChanged;
            watcher.Renamed += SignalChanged;
            watcher.Error += SignalError;
            watcher.EnableRaisingEvents = true;
        }
        _changes.Writer.TryWrite(0);
        _loop = RunAsync();
    }

    private void SignalChanged(object sender, FileSystemEventArgs change) => _changes.Writer.TryWrite(0);

    private void SignalError(object sender, ErrorEventArgs error) => RequestRescan();

    internal void RequestRescan()
    {
        Interlocked.Exchange(ref _rescan, 1);
        _changes.Writer.TryWrite(0);
    }

    internal async Task SampleAsync(bool force)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_finished) return;
            if (!force && _lastSample != 0)
            {
                var delay = SampleInterval - Stopwatch.GetElapsedTime(_lastSample);
                if (delay > TimeSpan.Zero) await Task.Delay(delay, _stop.Token).ConfigureAwait(false);
            }
            force |= Interlocked.Exchange(ref _rescan, 0) != 0;
            _lastSample = Stopwatch.GetTimestamp();
            var sampledAt = DateTimeOffset.UtcNow;
            var buffer = ArrayPool<byte>.Shared.Rent(CheckpointBytes);
            try { SampleFiles(sampledAt, buffer, force); }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
        { _failure ??= "execution_log_read_failed"; _raw.FailFiles(_failure); }
        finally { _gate.Release(); }
    }

    private void SampleFiles(DateTimeOffset sampledAt, byte[] buffer, bool force)
    {
        foreach (var selector in _selectors)
        {
            var path = FileLogCandidates.Select(selector, sampledAt);
            if (path is null) continue;
            var declaration = checked((int)selector.Target.DeclarationIndex);
            var identity = PhysicalObjectIdentity.Read(path);
            var key = (declaration, identity);
            if (!_open.TryGetValue(key, out var file))
            {
                foreach (var previous in _open.Values.Where(value => value.Declaration == declaration && value.LastSample != _lastSample))
                    Read(previous, previous.Stream, sampledAt, buffer, force);
                var input = Open(path);
                try
                {
                    var parent = PhysicalObjectIdentity.Read(Path.GetDirectoryName(path)!);
                    if (PhysicalObjectIdentity.Read(input.SafeFileHandle) != identity) throw new IOException("execution_log_identity_changed");
                    var existed = _baseline.TryGetValue(key, out var before);
                    file = new(path, identity, parent, input) { Declaration = declaration, Offset = before.Length,
                        CheckpointOffset = before.CheckpointOffset, Checkpoint = before.Checkpoint ?? [] };
                    file.Epoch = _raw.OpenFile(new(0, declaration, path, identity, parent, sampledAt, file.Offset,
                        existed ? "baseline" : "created", null, null, true));
                    _open.Add(key, file);
                }
                catch { input.Dispose(); throw; }
            }
            Read(file, file.Stream, sampledAt, buffer, force);
        }
        foreach (var file in _open.Values.Where(value => value.LastSample != _lastSample))
            Read(file, file.Stream, sampledAt, buffer, force);
    }

    private void Read(LogCursor file, FileStream input, DateTimeOffset sampledAt, byte[] buffer, bool force)
    {
        file.LastSample = _lastSample;
        var length = input.Length;
        var lastWrite = File.GetLastWriteTimeUtc(input.SafeFileHandle);
        if (!force && file.Sampled && file.Offset == length && file.LastWriteTimeUtc == lastWrite) return;
        var expected = file.Checkpoint;
        if (expected.Length != 0)
        {
            var available = checked((int)Math.Clamp(length - file.CheckpointOffset, 0, expected.Length));
            var current = buffer.AsSpan(0, available); input.Position = Math.Min(file.CheckpointOffset, length); input.ReadExactly(current);
            var common = 0; while (common < current.Length && current[common] == expected[common]) common++;
            if (common != expected.Length)
            {
                _raw.EndFile(file.Epoch, false);
                file.Offset = length < file.CheckpointOffset ? 0 : file.CheckpointOffset + common;
                if (length < file.CheckpointOffset) { _failure ??= "execution_log_rewrite_prefix_unknown"; _raw.FailFiles(_failure); }
                file.Epoch = _raw.OpenFile(new(0, file.Declaration, file.Path, file.Identity, file.Parent, sampledAt,
                    file.Offset, "rewritten", null, null, true));
            }
        }
        else if (length < file.Offset) throw new IOException("execution_log_offset_unknown");
        // Keep only the verified overlap. The rest comes from the exact bytes delivered to the recorder.
        var checkpointStart = Math.Max(0, length - CheckpointBytes);
        var checkpoint = PrepareCheckpoint(input, expected, file.CheckpointOffset, file.Offset, length);
        input.Position = file.Offset;
        while (file.Offset < length)
        {
            var count = input.Read(buffer, 0, checked((int)Math.Min(8192, length - file.Offset)));
            if (count == 0) throw new IOException("execution_log_read_incomplete");
            _activity.FileBytes(count);
            _raw.WriteFile(file.Epoch, file.Offset, buffer.AsSpan(0, count));
            var start = Math.Max(file.Offset, checkpointStart);
            if (start < file.Offset + count)
                buffer.AsSpan((int)(start - file.Offset), (int)(file.Offset + count - start))
                    .CopyTo(checkpoint.AsSpan((int)(start - checkpointStart)));
            file.Offset += count;
        }
        file.CheckpointOffset = checkpointStart;
        file.Checkpoint = checkpoint;
        file.LastWriteTimeUtc = lastWrite; file.Sampled = true;
    }

    internal static byte[] PrepareCheckpoint(Stream input, byte[] previous, long previousStart, long verifiedEnd, long length)
    {
        var size = (int)Math.Min(length, CheckpointBytes);
        var start = length - size;
        var next = previous.Length == size ? previous : new byte[size];
        var overlap = Math.Max(previousStart, start);
        if (verifiedEnd > overlap)
            previous.AsSpan(checked((int)(overlap - previousStart)), (int)(verifiedEnd - overlap))
                .CopyTo(next.AsSpan((int)(overlap - start)));
        if (start < previousStart && verifiedEnd > start)
        {
            // A truncation moved the window backwards into bytes outside the old checkpoint.
            input.Position = start;
            input.ReadExactly(next.AsSpan(0, (int)(Math.Min(previousStart, verifiedEnd) - start)));
        }
        return next;
    }

    internal async Task FinishAsync(string? stopFailure)
    {
        _stop.Cancel(); if (_loop is not null) await _loop.ConfigureAwait(false);
        if (_finished) return;
        await SampleAsync(true).ConfigureAwait(false);
        _finished = true; _raw.CompleteFiles(_failure ?? stopFailure);
    }

    private async Task RunAsync()
    {
        try
        {
            while (await _changes.Reader.WaitToReadAsync(_stop.Token).ConfigureAwait(false))
            {
                while (_changes.Reader.TryRead(out _)) { }
                await SampleAsync(force: false).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
    }

    public void Dispose()
    {
        if (!_finished) throw new IOException("execution_log_collection_pending");
        foreach (var watcher in _watchers) watcher.Dispose();
        foreach (var file in _open.Values) file.Stream.Dispose();
        foreach (var handle in _held) handle.Dispose();
        _stop.Dispose(); _gate.Dispose();
    }

    private static FileStream Open(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        path = PathGuard.Resolve(Path.GetDirectoryName(path)!, path);
        // An external writer can append or replace the file between samples.
        var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 1);
        try
        {
            PhysicalObjectIdentity.RequireSingleLink(input.SafeFileHandle);
            return input;
        }
        catch { input.Dispose(); throw; }
    }


}

internal static class FileLogCandidates
{
    internal static IReadOnlyList<string> Baseline(ExecutionLogSelector selector)
    {
        var scope = selector.Target.ScopePath;
        if (selector.Target.Selector == "file") return Attributes(scope) is { } attributes
            ? (attributes & FileAttributes.Directory) == 0 ? [scope] : throw new IOException("execution_log_file_shape_changed") : [];
        var depth = selector.Target.Selector == "latestFile" ? 1 :
            Path.GetRelativePath(scope, selector.Expand(DateTimeOffset.UnixEpoch)).Split(Path.DirectorySeparatorChar).Length;
        var files = new List<string>(); var pending = new Queue<(string Path, int Depth)>(); var visited = 0; pending.Enqueue((scope, 0));
        while (pending.TryDequeue(out var directory))
        {
            _ = PhysicalPathPolicy.NormalizeWithoutLinks(directory.Path);
            if (Attributes(directory.Path) is not { } attributes) continue;
            if ((attributes & FileAttributes.Directory) == 0) throw new IOException("execution_log_scope_shape_changed");
            var entries = Directory.EnumerateFileSystemEntries(directory.Path).Take(ExecutionLogSelectors.MaximumCandidates + 1).ToArray();
            if (entries.Length > ExecutionLogSelectors.MaximumCandidates) throw new IOException("execution_log_candidate_limit");
            foreach (var path in entries.Order(StringComparer.Ordinal))
            {
                if (++visited > ExecutionLogSelectors.MaximumCandidates) throw new IOException("execution_log_candidate_limit");
                _ = PhysicalPathPolicy.NormalizeWithoutLinks(path);
                if ((File.GetAttributes(path) & FileAttributes.Directory) != 0) { if (directory.Depth + 1 < depth) pending.Enqueue((path, directory.Depth + 1)); }
                else if (directory.Depth + 1 == depth && (selector.Target.Selector != "latestMatchingFile" || selector.Potential(path))) files.Add(path);
                if (files.Count + pending.Count > ExecutionLogSelectors.MaximumCandidates) throw new IOException("execution_log_candidate_limit");
            }
        }
        return files;
    }

    internal static string? Select(ExecutionLogSelector selector, DateTimeOffset sampledAt)
    {
        var path = selector.Expand(sampledAt);
        if (selector.Target.Selector == "file") return Attributes(path) is { } attributes
            ? (attributes & FileAttributes.Directory) == 0 ? PhysicalPathPolicy.NormalizeWithoutLinks(path) : throw new IOException("execution_log_file_shape_changed") : null;
        var directory = selector.Target.Selector == "latestFile" ? path : Path.GetDirectoryName(path)!;
        var pattern = selector.Target.Selector == "latestFile" ? "*" : Path.GetFileName(path);
        _ = PhysicalPathPolicy.NormalizeWithoutLinks(directory);
        if (Attributes(directory) is not { } directoryAttributes) return null;
        if ((directoryAttributes & FileAttributes.Directory) == 0) throw new IOException("execution_log_scope_shape_changed");
        var entries = Directory.EnumerateFileSystemEntries(directory).Take(ExecutionLogSelectors.MaximumCandidates + 1).ToArray();
        if (entries.Length > ExecutionLogSelectors.MaximumCandidates) throw new IOException("execution_log_candidate_limit");
        var candidates = entries.Where(candidate => (File.GetAttributes(PhysicalPathPolicy.NormalizeWithoutLinks(candidate)) & FileAttributes.Directory) == 0 &&
            System.IO.Enumeration.FileSystemName.MatchesSimpleExpression(pattern, Path.GetFileName(candidate), ignoreCase: true)).ToArray();
        foreach (var candidate in candidates) _ = PhysicalPathPolicy.NormalizeWithoutLinks(candidate);
        return candidates.OrderByDescending(File.GetLastWriteTimeUtc).ThenBy(value => value, StringComparer.Ordinal).FirstOrDefault();
    }

    internal static FileAttributes? Attributes(string path)
    {
        _ = PhysicalPathPolicy.NormalizeWithoutLinks(path);
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
}
