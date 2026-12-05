using System.Buffers;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Threading.Channels;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
internal sealed class FileLogTailer : IDisposable
{
    private sealed class LogCursor(string path, PhysicalObjectIdentity identity, PhysicalObjectIdentity parent)
    {
        internal readonly string Path = path;
        internal readonly PhysicalObjectIdentity Identity = identity, Parent = parent;
        internal string ReadPath = path;
        internal long Offset, CheckpointOffset;
        internal long LastSample;
        internal byte[] Checkpoint = [];
        internal DateTime LastWriteTimeUtc;
        internal bool Sampled;
        internal int Epoch;
        internal int Declaration;
    }

    private readonly FileLogBaseline _baseline;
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

    internal FileLogTailer(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        StepEvidenceBinding binding, RawOutputRecorder raw, ExecutionOutputActivity activity)
    {
        _raw = raw; _activity = activity;

        using var history = AttemptPlanReadScope.HoldAttempt(instance, contracts, database, binding.ParentJournalId);
        var context = new StepEvidenceReader(instance, database, contracts).Context(binding, "process");
        var reference = context.Job.FileLogBaseline ?? throw new IOException("execution_log_baseline_missing");
        _selectors = ExecutionLogSelectors.Read(instance, contracts, context.Total, binding.StepId);
        _baseline = LogBaselineCodec.Read(instance, reference, binding.ParentJournalId, binding.StepId, binding.JobName,
            context.Total.Steps.Single(step => step.StepId == binding.StepId).LogTargets);
        try
        {

            foreach (var scope in _baseline.Scopes)
            {
                _held.Add(StableDirectoryLease.Acquire(scope.AncestorPath));
                if (PhysicalObjectIdentity.Read(scope.AncestorPath) != scope.Identity) throw new IOException("execution_log_scope_identity_changed");
            }
        }
        catch { foreach (var handle in _held) handle.Dispose(); throw; }
    }

    internal void Start()
    {
        if (_loop is not null || _finished) throw new IOException("execution_log_capture_already_started");
        foreach (var group in _baseline.Scopes.GroupBy(scope => scope.AncestorPath, StringComparer.OrdinalIgnoreCase))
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
            var buffer = ArrayPool<byte>.Shared.Rent(LogBaselineCodec.CheckpointBytes);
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
            using var input = LogBaselineCodec.Open(path);
            var identity = PhysicalObjectIdentity.Read(input.SafeFileHandle);
            var key = (checked((int)selector.Target.DeclarationIndex), identity);
            if (!_open.TryGetValue(key, out var item))
            {
                // Drain the displaced file before admitting the replacement's first bytes.
                foreach (var previous in _open.Values.Where(file => file.Declaration == key.Item1 &&
                    StringComparer.OrdinalIgnoreCase.Equals(file.Path, path)))
                    ReadDisplaced(previous, sampledAt, buffer, force: true);
                var parent = PhysicalObjectIdentity.Read(Path.GetDirectoryName(path)!);
                if (PhysicalObjectIdentity.Read(path) != identity) throw new IOException("execution_log_identity_changed");
                item = new LogCursor(path, identity, parent) { Declaration = key.Item1 };
                var before = _baseline.Candidates.FirstOrDefault(candidate => candidate.DeclarationIndex == item.Declaration && candidate.Identity == identity);
                if (before is not null)
                {
                    item.Offset = before.Length; item.CheckpointOffset = before.CheckpointOffset;
                    item.Checkpoint = before.Checkpoint;
                }
                item.Epoch = _raw.OpenFile(new(0, item.Declaration, path, identity, parent, sampledAt, item.Offset,
                    before is null ? "created" : "baseline", null, null, true));
                _open.Add(key, item);
            }
            item.ReadPath = path;
            Read(item, input, sampledAt, buffer, force);
        }
        foreach (var file in _open.Values) ReadDisplaced(file, sampledAt, buffer, force);
    }

    private void ReadDisplaced(LogCursor cursor, DateTimeOffset sampledAt, byte[] buffer, bool force)
    {
        if (cursor.LastSample == _lastSample) return;
        using var current = TryOpen(cursor.ReadPath, cursor.Identity);
        if (current is not null)
        {
            Read(cursor, current, sampledAt, buffer, force);
            return;
        }
        var directory = Path.GetDirectoryName(cursor.Path)!;
        if (!Directory.Exists(directory)) return;
        var candidates = Directory.EnumerateFiles(directory).Take(ExecutionLogSelectors.MaximumCandidates + 1).ToArray();
        if (candidates.Length > ExecutionLogSelectors.MaximumCandidates) throw new IOException("execution_log_candidate_limit");
        foreach (var path in candidates)
        {
            using var renamed = TryOpen(path, cursor.Identity);
            if (renamed is null) continue;
            cursor.ReadPath = path;
            Read(cursor, renamed, sampledAt, buffer, force: true);
            return;
        }
    }

    private static FileStream? TryOpen(string path, PhysicalObjectIdentity expected)
    {
        if (!File.Exists(path)) return null;
        FileStream? stream = null;
        try
        {
            if (PhysicalObjectIdentity.Read(path) != expected) return null;
            stream = LogBaselineCodec.Open(path);
            if (PhysicalObjectIdentity.Read(stream.SafeFileHandle) != expected) return null;
            var result = stream;
            stream = null;
            return result;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException) { return null; }
        finally { stream?.Dispose(); }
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
        input.Position = file.Offset;
        while (file.Offset < length)
        {
            var count = input.Read(buffer, 0, checked((int)Math.Min(8192, length - file.Offset)));
            if (count == 0) throw new IOException("execution_log_read_incomplete");
            _activity.FileBytes(count); _raw.WriteFile(file.Epoch, file.Offset, buffer.AsSpan(0, count)); file.Offset += count;
        }
        file.CheckpointOffset = Math.Max(0, file.Offset - LogBaselineCodec.CheckpointBytes);
        var checkpointLength = checked((int)(file.Offset - file.CheckpointOffset));
        if (file.Checkpoint.Length != checkpointLength) file.Checkpoint = new byte[checkpointLength];
        input.Position = file.CheckpointOffset; input.ReadExactly(file.Checkpoint);
        file.LastWriteTimeUtc = lastWrite; file.Sampled = true;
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
        foreach (var handle in _held) handle.Dispose();
        _stop.Dispose(); _gate.Dispose();
    }
}
