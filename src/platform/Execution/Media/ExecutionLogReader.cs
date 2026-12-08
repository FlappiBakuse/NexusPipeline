using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Records;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace NexusPipeline.Platform.Execution;

public sealed class ExecutionLogReader(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts) : IRunLogReader
{
    public RunLogDescription Describe(RunLogKey key)
    {
        using var lease = RunMediaRetention.Hold(instance, key.RunId);
        return Description(key, Read(key));
    }

    public ExecutionRunView ReadArchivedReport(Guid runId, Guid attemptId) =>
        RunSummaryArchive.ReadReport(instance, runId, attemptId);

    public RunLogTail ReadTail(RunLogKey key, int maximumBytes)
    {
        if (maximumBytes is < 1 or > 65536) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        using var lease = RunMediaRetention.Hold(instance, key.RunId);
        var raw = Read(key);
        var description = Description(key, raw);
        if (description.ContentAvailability == RecordContentAvailability.Retired) throw new RetiredContentException();
        var slices = new List<RunLogSlice>();
        using var input = RunLogFile.Open(instance, raw.Reference.RelativePath);
        var remaining = maximumBytes;
        for (var index = raw.Parts.Length - 1; index >= 0 && remaining > 0 && slices.Count < 32; index--)
        {
            var part = raw.Parts[index];
            var bytes = RunLogFile.Read(input, part.Content, remaining);
            var delta = part.Content.SizeBytes - bytes.Length;
            slices.Add(new(part.Offset + delta, Source(part), part.FileSourceId, bytes, part.FileOffset + delta));
            remaining -= bytes.Length;
        }
        slices.Reverse();
        return new(description, slices.AsReadOnly(), slices.Sum(slice => (long)slice.Bytes.Length) < description.RecordedBytes);
    }

    public Stream OpenPart(RunLogKey key, string snapshotSha256, int partIndex) =>
        Open(key, snapshotSha256, source => partIndex >= 0 && partIndex < source.Parts.Length
            ? [source.Parts[partIndex].Content] : throw new IOException("record_log_snapshot_unbound"));

    public Stream OpenOriginal(RunLogKey key, string snapshotSha256) =>
        Open(key, snapshotSha256, source => source.Invocations.Where(item => item.LogEnd > item.LogStart)
            .Select(item => new RunLogSliceFile(item.RelativePath, item.LogStart, item.LogEnd - item.LogStart)).ToArray());

    private Stream Open(RunLogKey key, string snapshot, Func<ExecutionLogContent, IReadOnlyList<RunLogSliceFile>> select)
    {
        var lease = RunMediaRetention.Hold(instance, key.RunId);
        FileStream? input = null;
        try
        {
            var source = Read(key);
            if (source.Reference.Sha256 != snapshot) throw new IOException("record_log_snapshot_unbound");
            if (RunMediaRetention.IsRetired(instance, key.RunId, RetirementContentKind.Logs)) throw new RetiredContentException();
            var slices = select(source);
            input = RunLogFile.Open(instance, source.Reference.RelativePath);
            if (slices.Any(slice => slice.Offset > input.Length - slice.SizeBytes)) throw Invalid();
            return new RunLogReadStream(input, slices, lease);
        }
        catch
        {
            input?.Dispose();
            lease.Dispose();
            throw;
        }
    }

    private ExecutionLogContent Read(RunLogKey key)
    {
        if (key.RunId == Guid.Empty || key.AttemptId == Guid.Empty || !Enum.IsDefined(key.Role) || key.InvocationOrdinal is < 1 or > 99 ||
            key.StepId is not { Length: > 0 and <= 120 } || key.StepId.Any(character =>
                character is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.')))
            throw new ArgumentException("record_log_query_invalid");
        if (database.InstanceId != instance.InstanceId || !StringComparer.OrdinalIgnoreCase.Equals(database.DatabasePath,
            DatabaseLayout.RuntimePath(instance))) throw Invalid();
        return RunLogIndex.Read(instance, key) ?? throw new IOException("record_log_not_captured");
    }

    internal IReadOnlyList<IndexedRunLog> CaptureIndex(AttemptReceipt receipt)
    {
        using var context = new ExecutionRunReport(instance, database, contracts).Context(receipt.Facts.RunId, receipt.Facts.AttemptId);
        if (context.Receipt != receipt) throw Invalid();
        var blobs = new RuntimePayloadStore(instance, contracts);
        var logs = new List<IndexedRunLog>();
        var position = 0;
        foreach (var step in context.Total.Steps)
        {
            var start = logs.Count;
            AddHooks(RunLogRole.PreHook, "preHook");
            if (context.Results.Main.TryGetValue(step.StepId, out var main))
                foreach (var invocation in main.Collected)
                    Add(invocation.Binding, RunLogRole.Main, StepEvidenceCodec.Read(blobs, invocation.Binding, invocation.Latest.Artifact).RawOutput);
            if (logs.Count > start && logs[^1].Key.Role == RunLogRole.Main) position++;
            AddHooks(RunLogRole.PostHook, "postHook");

            void AddHooks(RunLogRole role, string wireRole)
            {
                if (!context.Results.Hooks.TryGetValue((step.StepId, wireRole), out var hooks)) return;
                var before = logs.Count;
                foreach (var hook in hooks)
                {
                    var writer = new StepEvidenceReader(instance, database, contracts).
                        ContextFromValidatedRead(hook.Binding, context.Registered, context.Attempt, context.Total, context.Journal, wireRole);
                    Add(hook.Binding, role, new HookEvidenceReader(instance, database, contracts)
                        .ReadValidatedOutput(hook.Binding, wireRole, hook.Artifact, writer)?.Reference);
                }
                if (logs.Count > before) position++;
            }
        }
        return logs;

        void Add(StepEvidenceBinding binding, RunLogRole role, RawOutputReference? output)
        {
            if (output is null) return;
            var ordinal = ExecutionInvocationCodec.OrdinalForJob(context.Journal.Root, binding.StepId, binding.JobName);
            logs.Add(new(new(receipt.Facts.RunId, receipt.Facts.AttemptId, binding.StepId, role),
                ordinal, binding, output) { Position = position });
        }
    }

    private RunLogDescription Description(RunLogKey key, ExecutionLogContent source)
    {
        var availability = RunMediaRetention.IsRetired(instance, key.RunId, RetirementContentKind.Logs)
            ? RecordContentAvailability.Retired : RecordContentAvailability.Available;
        return new(key, source.Reference.Sha256, source.ObservedBytes, source.ObservedBytes - source.DiscardedBytes,
            source.DiscardedBytes, source.IsComplete, Array.AsReadOnly(source.Parts.Select((part, index) =>
                new RunLogPart(index, part.Offset, Source(part), part.FileSourceId, part.FileOffset, part.Content.SizeBytes,
                    ExecutionLogAggregation.PartId(source.Reference, index)) { ContentAvailability = availability }).ToArray()))
            { ContentAvailability = availability };
    }

    private static string Source(RawOutputPart part) => part.FileSourceId is not null ? "file" :
        part.Source == NexusPipeline.Platform.Processes.ProcessOutputSource.StandardOutput ? "standardOutput" : "standardError";
    private static IOException Invalid() => new("record_log_execution_unbound");
}

internal sealed record RunLogSnapshot(string RelativePath, string Sha256);
internal sealed record ExecutionLogContent(RunLogSnapshot Reference, long ObservedBytes, long DiscardedBytes,
    bool IsComplete, ImmutableArray<RawOutputPart> Parts, IReadOnlyList<RawOutputReference> Invocations);

internal static class ExecutionLogAggregation
{
    internal static ExecutionLogContent Create(RunLogKey key,
        IReadOnlyList<(int Ordinal, RawOutputReference Reference, RawOutputManifest Raw)> sources)
    {
        if (sources.Count is < 1 or > 99) throw Invalid();
        var invocations = sources.Select(source => source.Reference).ToArray();
        var first = invocations[0];
        if (invocations.Any(reference => reference.RelativePath != first.RelativePath)) throw Invalid();
        var metadata = JsonSerializer.SerializeToUtf8Bytes(invocations);
        var snapshot = new RunLogSnapshot(first.RelativePath, Convert.ToHexStringLower(SHA256.HashData(metadata)));
        long observed = 0, discarded = 0;
        var parts = ImmutableArray.CreateBuilder<RawOutputPart>();
        foreach (var source in sources)
        {
            if (source.Raw.Binding.RunId != key.RunId || source.Raw.Binding.AttemptId != key.AttemptId ||
                source.Raw.Binding.StepId != key.StepId) throw Invalid();
            parts.AddRange(source.Raw.Parts.Select(part => part with { Offset = checked(part.Offset + observed) }));
            observed = checked(observed + source.Raw.ObservedBytes);
            discarded = checked(discarded + source.Raw.DiscardedBytes);
        }
        if (parts.Count > RawOutputCodec.MaximumParts || observed - discarded > RawOutputCodec.MaximumRecordedBytes)
            throw Invalid();
        return new(snapshot, observed, discarded, sources.All(source => source.Raw.IsComplete), parts.ToImmutable(), invocations);
    }

    internal static string PartId(RunLogSnapshot snapshot, int index)
        => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(FormattableString.Invariant($"{snapshot.Sha256}:{index}"))));

    private static IOException Invalid() => new("record_log_invocations_unbound");
}

internal sealed record IndexedRunLog(RunLogKey Key, int Ordinal, StepEvidenceBinding Binding, RawOutputReference Output)
{
    public int Position { get; init; }
}

internal static class RunLogIndex
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static void Index(SqliteConnection connection, SqliteTransaction transaction, IndexedRunLog log)
    {
        Require(log);
        using var command = DatabaseConnections.Command(connection, transaction, """
            INSERT INTO run_log_files VALUES ($run,$attempt,$step,$role,$ordinal,$json)
            ON CONFLICT(run_id,attempt_id,step_id,role,ordinal) DO UPDATE SET record_json=excluded.record_json
            WHERE run_log_files.record_json=excluded.record_json;
            """);
        Bind(command, log.Key);
        command.Parameters.AddWithValue("$ordinal", log.Ordinal);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(log, Json));
        if (command.ExecuteNonQuery() != 1) throw RunLogFile.Invalid();
    }

    internal static IReadOnlyList<IndexedRunLog> ReadAttempt(RuntimeInstance instance, Guid run, Guid attempt)
    {
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        using var command = DatabaseConnections.Command(connection, null, """
            SELECT record_json FROM run_log_files WHERE run_id=$run AND attempt_id=$attempt ORDER BY step_id,role,ordinal LIMIT 409601;
            """);
        command.Parameters.AddWithValue("$run", run.ToString("D"));
        command.Parameters.AddWithValue("$attempt", attempt.ToString("D"));
        return ReadRows(instance, command, 409600, log => log.Key.RunId == run && log.Key.AttemptId == attempt);
    }

    internal static ExecutionLogContent? Read(RuntimeInstance instance, RunLogKey key)
    {
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        using var command = DatabaseConnections.Command(connection, null, """
            SELECT record_json FROM run_log_files
            WHERE run_id=$run AND attempt_id=$attempt AND step_id=$step AND role=$role
              AND ($ordinal IS NULL OR ordinal=$ordinal)
            ORDER BY ordinal LIMIT 100;
            """);
        Bind(command, key);
        command.Parameters.AddWithValue("$ordinal", (object?)key.InvocationOrdinal ?? DBNull.Value);
        var logs = ReadRows(instance, command, 99, log => log.Key == (key with { InvocationOrdinal = null }) &&
            (key.InvocationOrdinal is null || key.InvocationOrdinal == log.Ordinal));
        return logs.Count == 0 ? null : ExecutionLogAggregation.Create(key, logs.Select(log =>
            (log.Ordinal, log.Output, RawOutputCodec.ReadDirect(instance, log.Binding, log.Output))).ToArray());
    }

    private static List<IndexedRunLog> ReadRows(RuntimeInstance instance, SqliteCommand command, int limit, Func<IndexedRunLog, bool> matches)
    {
        using var rows = command.ExecuteReader();
        var logs = new List<IndexedRunLog>();
        while (rows.Read())
        {
            var log = Decode(rows.GetString(0));
            if (logs.Count == limit || log.Binding.InstanceId != instance.InstanceId || !matches(log))
                throw RunLogFile.Invalid();
            logs.Add(log);
        }
        return logs;
    }

    internal static void Require(IndexedRunLog log)
    {
        if (log.Key is null || log.Key.InvocationOrdinal is not null || log.Ordinal is < 1 or > 99 || log.Position is < 0 or > 4095 || log.Binding is null ||
            log.Key.RunId != log.Binding.RunId || log.Key.AttemptId != log.Binding.AttemptId || log.Key.StepId != log.Binding.StepId ||
            !Enum.IsDefined(log.Key.Role) || log.Output is null) throw RunLogFile.Invalid();
    }

    private static IndexedRunLog Decode(string json)
    {
        var log = JsonSerializer.Deserialize<IndexedRunLog>(json, Json) ?? throw RunLogFile.Invalid();
        Require(log);
        return log;
    }

    private static void Bind(SqliteCommand command, RunLogKey key)
    {
        command.Parameters.AddWithValue("$run", key.RunId.ToString("D"));
        command.Parameters.AddWithValue("$attempt", key.AttemptId.ToString("D"));
        command.Parameters.AddWithValue("$step", key.StepId);
        command.Parameters.AddWithValue("$role", (int)key.Role);
    }
}

public sealed class LogCatalogReader(RuntimeInstance instance, NexusStateDatabase database) : IRunLogCatalog
{
    public LogCatalogPage ReadPage(LogCatalogQuery query)
    {
        LogCatalogPolicy.Validate(query);
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot)
            throw RunLogFile.Invalid();
        using var lease = RunMediaRetention.Hold(instance, query.RunId);
        var rows = RunLogIndex.ReadAttempt(instance, query.RunId, query.AttemptId);
        if (rows.Count == 0 && new AttemptReceiptStore(database).Read(query.AttemptId)?.Facts.RunId != query.RunId)
            throw RunLogFile.Invalid();
        var availability = RunMediaRetention.IsRetired(instance, query.RunId, RetirementContentKind.Logs)
            ? RecordContentAvailability.Retired : RecordContentAvailability.Available;
        var groups = rows.GroupBy(item => item.Position).OrderBy(group => group.Key).ToArray();
        if (groups.Where((group, index) => group.Key != index).Any()) throw RunLogFile.Invalid();
        var selected = groups.Skip(query.AfterPosition + 1).Take(query.Limit).Select(group =>
        {
            var key = group.First().Key;
            if (group.Any(item => item.Key != key)) throw RunLogFile.Invalid();
            var output = ExecutionLogAggregation.Create(key, group.OrderBy(item => item.Ordinal).Select(item =>
                (item.Ordinal, item.Output, RawOutputCodec.ReadDirect(instance, item.Binding, item.Output))).ToArray());
            return new LogCatalogItem(group.Key, key, output.Reference.Sha256, output.ObservedBytes,
                output.ObservedBytes - output.DiscardedBytes, output.DiscardedBytes, output.IsComplete, output.Parts.Length)
                { ContentAvailability = availability };
        }).ToArray();
        return new(selected, groups.Length > query.AfterPosition + 1 + query.Limit ? selected[^1].Position : null);
    }
}

public sealed class LogCatalogProjection(RuntimeInstance instance, NexusStateDatabase database,
    ContractReader contracts, InstanceLease lease) : IAttemptTerminalObserver
{
    public void OnCommitted(AttemptReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt); lease.VerifyHeld(instance);
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot ||
            !StringComparer.OrdinalIgnoreCase.Equals(database.DatabasePath, DatabaseLayout.RuntimePath(instance)))
            throw RunLogFile.Invalid();
        lease.PublishExecution(() =>
        {
            var entries = new ExecutionLogReader(instance, database, contracts).CaptureIndex(receipt);
            database.Write((connection, transaction) =>
            {
                foreach (var item in entries) RunLogIndex.Index(connection, transaction, item);
                return true;
            }, false);
        });
    }
}

internal static class LogCatalogInventory
{
    internal static void VerifyCatalog(NexusStateDatabase database)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM run_log_files l JOIN attempt_receipts a USING(attempt_id) WHERE l.run_id<>a.run_id);";
        if ((long)command.ExecuteScalar()! != 0) throw RunLogFile.Invalid();
    }
}

internal sealed class RunLogReadStream(FileStream file, IReadOnlyList<RunLogSliceFile> slices, IDisposable lease) : Stream
{
    private readonly long _length = slices.Sum(slice => slice.SizeBytes);
    private long _position, _readInSlice;
    private int _index;
    private bool _disposed;

    public override bool CanRead => !_disposed;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length { get { ObjectDisposedException.ThrowIf(_disposed, this); return _length; } }
    public override long Position { get => _position; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var count = Prepare(buffer.Length);
        if (count == 0) return 0;
        var read = file.Read(buffer[..count]);
        Advance(read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var count = Prepare(buffer.Length);
        if (count == 0) return 0;
        var read = await file.ReadAsync(buffer[..count], cancellationToken).ConfigureAwait(false);
        Advance(read);
        return read;
    }

    private int Prepare(int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (count == 0 || _index == slices.Count) return 0;
        var slice = slices[_index];
        file.Position = slice.Offset + _readInSlice;
        return (int)Math.Min(count, slice.SizeBytes - _readInSlice);
    }

    private void Advance(int count)
    {
        if (count == 0) throw RunLogFile.Invalid();
        _position += count;
        _readInSlice += count;
        if (_readInSlice != slices[_index].SizeBytes) return;
        _readInSlice = 0;
        _index++;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            try { file.Dispose(); }
            finally { lease.Dispose(); }
        }
        base.Dispose(disposing);
    }

    public override void Flush() => ObjectDisposedException.ThrowIf(_disposed, this);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
