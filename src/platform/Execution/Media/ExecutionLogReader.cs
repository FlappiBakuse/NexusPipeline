using NexusPipeline.Platform.Composition;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Records;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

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

    public ExecutionRunView ReadReport(Guid runId, Guid attemptId)
    {
        if (runId == Guid.Empty || attemptId == Guid.Empty || database.InstanceId != instance.InstanceId ||
            database.RuntimeRoot != instance.RuntimeRoot) throw Invalid();
        using var saved = Context(runId, attemptId);
        var blobs = new RuntimePayloadStore(instance, contracts);
        var main = saved.Results.Main;
        var lifecycle = StepResultCodec.Coverage(saved.Journal.Root, saved.Total).ToDictionary(item => item.StepId);
        var skipped = BindingSkipCodec.Read(saved.Journal.Root, saved.Total).Select(item => item.StepId).ToHashSet(StringComparer.Ordinal);
        var steps = saved.Total.Steps.Select(step =>
        {
            main.TryGetValue(step.StepId, out var history);
            var result = history?.Latest;
            StepEvidenceDocument? evidence = null;
            IReadOnlyList<AdapterTaskObservation> observations = [];
            if (result is not null)
            {
                var reader = new StepEvidenceReader(instance, database, contracts);
                var context = reader.ContextFromValidatedRead(result.Binding, saved.Registered, saved.Attempt, saved.Total, saved.Journal, "process");
                evidence = reader.ReadValidatedEvidence(result.Binding, result.Latest.Artifact, context, saved.Terminal).Document;
                observations = DailyAdapterEvidence.Project(blobs, step, evidence);
            }
            var tasks = step.Tasks.Select(task =>
            {
                var value = observations.FirstOrDefault(item => item.TaskId == task.TaskId);
                return new ExecutionTaskView(task.TaskId, task.Title, task.IsSelected, task.IsEnabled,
                    Array.AsReadOnly(task.Dependencies.ToArray()), value?.State.ToString().ToLowerInvariant() ?? "unknown", value?.ReasonCode)
                    { WorkflowRole = task.WorkflowRole ?? "business", TitleLocales = task.TitleLocales?.ToDictionary(pair => pair.Key, pair => pair.Value.GetString()!),
                        CompletionKind = value is null ? null : NexusPipeline.Platform.Extensions.TaskAdapterProtocol.WriteObservation(value).CompletionKind };
            }).ToArray();
            return new ExecutionStepView(step.StepId, step.ScriptId, step.UserId, step.BindingId,
                Array.AsReadOnly(step.DependsOn.ToArray()), skipped.Contains(step.StepId) ? "skipped" :
                    result is { IsCollected: true, Latest.Engine: not EngineOutcome.NotStarted } ? "collected" : "notExecuted", Array.AsReadOnly(tasks))
            {
                Engine = result?.Latest.Engine.ToString(), Business = result?.Latest.Business.ToString(),
                ReasonCode = lifecycle[step.StepId].NotDispatchedReason ??
                    (result?.Latest.Business == BusinessOutcome.Unverified && saved.Receipt.Facts.Lifecycle == LifecycleOutcome.Cancelled
                        ? DispatchIntentCodec.Reason : result?.Latest.ReasonCode),
                MaximumInvocations = checked((int)(step.MaximumAttempts ?? 1)),
                Invocations = history is null ? [] : history.Collected.Select(item =>
                        Invocation(item, ExecutionInvocationCodec.OrdinalForJob(saved.Journal.Root, step.StepId, item.Binding.JobName),
                            blobs, item == result ? evidence : null))
                    .OrderBy(item => item.Ordinal).ToArray()
            };
        }).ToArray();
        return new(saved.Receipt.OperationId, runId, attemptId, saved.Attempt.AttemptOrdinal,
            "committed", false, Array.AsReadOnly(steps))
        {
            Accounts = steps.Where(step => step.UserId is not null).GroupBy(step => step.UserId).Select(group =>
                new ExecutionAccountView(Guid.Parse(group.Key!), AccountRecordProjection.Facts(saved.Receipt.Facts, group))).ToArray()
        };
    }

    private ExecutionInvocationView Invocation(StepResultState item, int ordinal, RuntimePayloadStore blobs, StepEvidenceDocument? validated)
    {
        var binding = item.Binding;
        var document = validated ?? StepEvidenceCodec.Read(blobs, binding, item.Latest.Artifact);
        var closure = new JobClosureStore(instance, database, contracts).ReadForExecutionEvidence(
            binding.ParentJournalId, binding.WriterId, binding.JobName, binding.SessionId, document.Closure ?? throw Invalid()) ?? throw Invalid();
        if (closure.Root != document.Root) throw Invalid();
        return new(ordinal, item.Latest.Engine.ToString(), item.Latest.Business.ToString(), item.Latest.ReasonCode)
        {
            StartedAt = closure.Root is { } root ? new DateTimeOffset(root.CreatedAtUtc) : null,
            EndedAt = closure.ClosedAt,
            DurationMilliseconds = closure.WasExecuted ? closure.RunElapsedMilliseconds : null
        };
    }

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

    private SavedContext Context(Guid runId, Guid attemptId)
    {
        RegisteredJournal registered;
        NexusPipeline.Core.Execution.AttemptReceipt receipt;
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
        using (var transaction = DatabaseConnections.BeginRead(connection))
        {
            receipt = AttemptReceiptStore.ReadInside(connection, transaction, attemptId) ?? throw Invalid();
            if (receipt.Facts.RunId != runId) throw Invalid();
            registered = OperationRecoveryStore.ReadInside(connection, transaction, receipt.JournalId);
            var source = StartSourceRows.Read(connection, transaction, receipt.OperationId);
            if (source.RunId != runId || source.JournalId != registered.JournalId || registered.Phase != JournalPhase.Committed)
                throw Invalid();
            transaction.Commit();
        }
        var history = AttemptPlanReadScope.HoldAttempt(instance, contracts, database, registered.JournalId);
        try
        {
            var metadata = database.AttemptReads?.Find(registered.JournalId)?
                .ReadPlanMetadata(registered, AttemptPreparedBinding.Reference(instance, registered));
            var attempt = metadata?.Plan ?? AttemptPreparedBinding.ReadPlan(instance, contracts, registered, null);
            var total = metadata?.Total ?? new ExecutionPlanCodec(instance, contracts, new(instance, contracts))
                .Read(AttemptPlanCodec.Reference(attempt.ExecutionPlan)).ReadWire();
            var journal = new OperationStateStore(instance, contracts).Read(registered.JournalId);
            if (journal.Revision != registered.Revision || journal.Phase != registered.Phase ||
                AttemptPreparedBinding.ExpectedReceipt(attempt, journal) != receipt) throw Invalid();
            return new(receipt, registered, attempt, total, journal) { History = history, Terminal = () => history.ReadTerminal(journal) };
        }
        catch { history.Dispose(); throw; }
    }

    private ExecutionLogContent? ReadSource(RunLogKey key, SavedContext savedContext, List<IndexedRunLog> index, int position)
    {
        var sources = new List<(int Ordinal, RawOutputReference Reference, RawOutputManifest Raw)>();
        if (key.Role == RunLogRole.Main)
        {
            if (savedContext.Results.Main.TryGetValue(key.StepId, out var history))
                foreach (var result in history.Collected)
                    Add(result.Binding, result, null);
        }
        else
        {
            var role = key.Role == RunLogRole.PreHook ? "preHook" : "postHook";
            if (savedContext.Results.Hooks.TryGetValue((key.StepId, role), out var invocations))
                foreach (var hook in invocations)
                    Add(hook.Binding, null, hook);
        }
        return sources.Count == 0 ? null : ExecutionLogAggregation.Create(key, sources);

        void Add(StepEvidenceBinding binding, StepResultState? result, HookResultIntent? hook)
        {
            int? ordinal = null;
            if (key.InvocationOrdinal is { } requested)
            {
                ordinal = Ordinal(binding);
                if (ordinal != requested) return;
            }
            if (ReadPhysicalSource(key, savedContext, result, hook) is { } item)
            {
                var invocation = ordinal ?? Ordinal(binding);
                sources.Add((invocation, item.Reference, item.Raw));
                index.Add(new(key, invocation, binding, item.Reference) { Position = position });
            }
        }

        int Ordinal(StepEvidenceBinding binding) =>
            ExecutionInvocationCodec.Ordinal(
                ExecutionInvocationCodec.ForJob(savedContext.Journal.Root, savedContext.Total, binding.JobName), key.StepId);
    }

    private (RawOutputReference Reference, RawOutputManifest Raw)? ReadPhysicalSource(RunLogKey key, SavedContext savedContext,
        StepResultState? physicalMain, HookResultIntent? physicalHook)
    {
        var (receipt, registered, attempt, total, journal) = savedContext;
        (RawOutputReference Reference, RawOutputManifest Raw)? output;
        if (key.Role == RunLogRole.Main)
        {
            var result = physicalMain;
            if (result is null || !result.IsCollected) throw Invalid();
            var binding = result.Binding;
            var reader = new StepEvidenceReader(instance, database, contracts);
            var context = reader.ContextFromValidatedRead(binding, registered, attempt, total, journal, "process");
            output = reader.ReadValidatedEvidence(binding, result.Latest.Artifact, context, savedContext.Terminal).Output;
        }
        else
        {
            var role = key.Role == RunLogRole.PreHook ? "preHook" : "postHook";
            var hook = physicalHook ?? throw Invalid();
            var binding = hook.Binding;
            var context = new StepEvidenceReader(instance, database, contracts)
                .ContextFromValidatedRead(binding, registered, attempt, total, journal, role);
            output = new HookEvidenceReader(instance, database, contracts)
                .ReadValidatedOutput(binding, role, hook.Artifact, context);
        }
        if (output is { } resolved && (resolved.Raw.Binding.RunId != key.RunId || resolved.Raw.Binding.AttemptId != key.AttemptId)) throw Invalid();
        return output;
    }


    internal LogCatalogSnapshot CaptureCatalog(NexusPipeline.Core.Execution.AttemptReceipt expected)
    {
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot) throw Invalid();
        using var context = Context(expected.Facts.RunId, expected.Facts.AttemptId);
        if (context.Receipt != expected) throw Invalid();
        return CaptureCatalog(expected, context);
    }

    internal LogCatalogSnapshot CaptureValidatedCatalog(NexusPipeline.Core.Execution.AttemptReceipt expected, AttemptWriterState state)
    {
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot) throw Invalid();
        _ = state.RequireValidatedRead();
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        AttemptWriterState.RequireCursor(connection, transaction, state.Journal, state.Gate.State, true);
        var source = StartSourceRows.Read(connection, transaction, expected.OperationId);
        StartSourceRows.RequireAttempt(source, state.Attempt);
        if (!state.IsExecutionStart || source.RunId != expected.Facts.RunId || source.JournalId != state.Journal.JournalId ||
            expected.JournalId != state.Journal.JournalId || state.Journal.Phase != JournalPhase.Committed ||
            state.Latest.Revision != state.Journal.Revision || AttemptPreparedBinding.ExpectedReceipt(state.Attempt, state.Latest) != expected ||
            AttemptReceiptStore.ReadInside(connection, transaction, expected.Facts.AttemptId) != expected) throw Invalid();
        transaction.Commit();
        return CaptureCatalog(expected, new(expected, state.Journal, state.Attempt, state.Total, state.Latest));
    }

    private LogCatalogSnapshot CaptureCatalog(NexusPipeline.Core.Execution.AttemptReceipt expected, SavedContext context)
    {
        var main = context.Results.Main;
        var hooks = context.Results.Hooks;
        var entries = new List<LogCatalogEntry>();
        var index = new List<IndexedRunLog>();
        var retired = RunMediaRetention.IsRetired(instance, expected.Facts.RunId, RetirementContentKind.Logs);
        var availability = new Dictionary<int, RecordContentAvailability>();
        foreach (var step in context.Total.Steps)
            foreach (var role in new[] { RunLogRole.PreHook, RunLogRole.Main, RunLogRole.PostHook })
            {
                if (role == RunLogRole.Main && (!main.TryGetValue(step.StepId, out var current) || !current.Latest.IsCollected))
                    continue;
                if (role == RunLogRole.PreHook && !hooks.ContainsKey((step.StepId, "preHook")) ||
                    role == RunLogRole.PostHook && !hooks.ContainsKey((step.StepId, "postHook"))) continue;
                var key = new RunLogKey(expected.Facts.RunId, expected.Facts.AttemptId, step.StepId, role);
                var position = entries.Count;
                if (ReadSource(key, context, index, position) is not { } saved) continue;
                availability.Add(position, retired ? RecordContentAvailability.Retired : RecordContentAvailability.Available);
                entries.Add(new(new(position, key, saved.Reference.Sha256, saved.ObservedBytes,
                    saved.Parts.Sum(item => item.Content.SizeBytes), saved.DiscardedBytes, saved.IsComplete, saved.Parts.Length), saved.Reference));
            }
        if (entries.Count > 4096) throw Invalid();
        return new(expected, context.Journal.Revision,
            context.Journal.Sha256, entries.AsReadOnly()) { ContentAvailability = availability, Index = index };
    }

    private sealed record SavedContext(NexusPipeline.Core.Execution.AttemptReceipt Receipt, RegisteredJournal Registered,
        RunAttemptPlan Attempt, ExecutionPlan Total, JournalDocument Journal) : IDisposable
    {
        internal AttemptPlanReadScope? History { get; init; }
        internal Func<JournalDocument?>? Terminal { get; init; }
        public void Dispose() => History?.Dispose();

        internal SavedResults Results { get; } = SavedResults.Read(Journal.Root, Total);
    }

    private sealed record SavedStepResults(StepResultState Latest, StepResultState[] Collected);

    private sealed record SavedResults(IReadOnlyDictionary<string, SavedStepResults> Main,
        IReadOnlyDictionary<(string StepId, string Role), HookResultIntent[]> Hooks)
    {
        internal static SavedResults Read(AttemptJournalView journal, ExecutionPlan total)
        {
            var views = ExecutionInvocationCodec.Views(journal);
            var main = views.SelectMany(view => StepResultCodec.Read(view, total)).GroupBy(item => item.Binding.StepId)
                .ToDictionary(group => group.Key, group => new SavedStepResults(group.Last(), group.Where(item => item.IsCollected)
                    .GroupBy(item => item.Binding.JobName).Select(invocation => invocation.Last()).ToArray()), StringComparer.Ordinal);
            var hooks = views.SelectMany(view => HookResultCodec.Read(view, total)).GroupBy(item => (item.StepId, item.Role))
                .ToDictionary(group => group.Key, group => group.GroupBy(item => item.Binding.JobName).Select(invocation => invocation.Last()).ToArray());
            return new(main, hooks);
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

internal sealed record RunLogSnapshot(string RelativePath, long SizeBytes, string Sha256);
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
        var snapshot = new RunLogSnapshot(first.RelativePath, metadata.LongLength, Convert.ToHexStringLower(SHA256.HashData(metadata)));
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
