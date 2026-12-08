using NexusPipeline.Platform.Storage.Sqlite;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed record ExecutionJournalCapacity(long Revisions, long MaximumDocumentBytes, long HistoryBytes, int Participants, int Receipts, int Jobs)
{
    internal bool IsCompleteMeasurement { get; init; } = true;
    internal bool Fits => IsCompleteMeasurement && Revisions <= JournalCapacityLimits.MaximumRevisions && MaximumDocumentBytes <= StrictJson.MaximumBytes &&
        HistoryBytes <= JournalCapacityLimits.MaximumHistoryBytes && Participants <= JournalCapacityLimits.MaximumParticipants &&
        Receipts <= JournalCapacityLimits.MaximumReceipts && Jobs <= JournalCapacityLimits.MaximumOwnedJobs;
}

internal static class JournalCapacityPolicy
{
    internal const string Reason = "execution_journal_capacity_exceeded";
    private static readonly Guid Placeholder = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
    private static readonly string Digest = new('f', 64);
    private const string Timestamp = "9999-12-31T23:59:59.9999999Z";

    internal static void Require(ExecutionPlan plan)
    {
        if (!Measure(plan).Fits) throw new ExecutionSelectionException(Reason);
    }

    internal static ExecutionJournalCapacity Measure(ExecutionPlan plan)
    {
        if (plan.Steps.Count == 0) throw new ArgumentException("execution_steps_invalid");
        var events = new List<(long Bytes, int Participants, int Receipts)>();
        foreach (var step in plan.Steps)
        {
            if (step.TotalTimeoutSeconds is > 0)
                Add(events, BindingTimeoutCodec.Participant(new(BindingTimeoutCodec.Format, 1, step.StepId, 99,
                    JournalCapacityLimits.MaximumRevisions, 9007199254740991), step.ScriptId), null);
            for (var invocation = 1; invocation <= (step.MaximumAttempts ?? 1); invocation++)
            {
                if (invocation > 1)
                    Add(events, ExecutionInvocationCodec.Participant(new(ExecutionInvocationCodec.Format, 1, step.StepId, invocation,
                        JournalCapacityLimits.MaximumRevisions, "Local\\NexusWorker-" + Placeholder.ToString("N"), DateTimeOffset.MaxValue,
                        plan.ConfigurationSlots.Where(slot => slot.StepId == step.StepId).Select(_ =>
                            new BlobReference($"blobs/plans/{Digest}.json", StrictJson.MaximumBytes, Digest)).ToImmutableArray())
                            { TaskRetry = RetryCapacity(step) }, step.ScriptId), null);
                AddStep(events, step);
            }
        }
        AddFinalization(events, plan);
        var groups = plan.ConfigurationSlots.GroupBy(slot => slot.StepId, StringComparer.Ordinal);
        foreach (var group in groups)
        {
            var slots = group.Select(slot => ProfileSnapshotService.Revisions.ResourceKey(PlanConfigurationSlots.Address(slot))).Order(StringComparer.Ordinal).ToImmutableArray();
            var intent = new SnapshotCompletionIntent(SnapshotCompletionIntent.FormatId, 1, Placeholder,
                Placeholder, Digest, Placeholder, Placeholder, new string('\uffff', 256), "interrupted", 9007199254740990, Digest, slots);
            for (var invocation = 1; invocation <= (plan.Steps.Single(step => step.StepId == group.Key).MaximumAttempts ?? 1); invocation++)
                Add(events, SnapshotIntentCodec.Participant(intent), Receipt("prepare-snapshot-completion", "completed", "configuration_snapshot_completion_pending"));
        }
        var journal = new RegisteredJournal(Placeholder, Placeholder, JournalKind.RunAttempt, JournalPhase.Prepared, 1,
            $"blobs/plans/{Digest}.json", Digest, plan.ResourceKeys);
        var initial = JsonSerializer.SerializeToNode(ExecutionInitialJournal.Create(Guid.Parse(plan.InstanceId), journal, plan.RunId, Placeholder.ToString("D")))!.AsObject();
        initial["phase"] = "quarantined"; initial["revision"] = JournalCapacityLimits.MaximumRevisions; initial["updatedAt"] = Timestamp;
        long size = JsonSerializer.SerializeToUtf8Bytes(initial).LongLength, history = size;
        // Larger increments first bound every valid ordering of append-only complete journal revisions.
        foreach (var item in events.OrderByDescending(item => item.Bytes)) { size = checked(size + item.Bytes); history = checked(history + size); }
        const int phaseOnlyRevisions = 4;
        history = checked(history + size * phaseOnlyRevisions);
        return new(1L + events.Count + phaseOnlyRevisions, size, history,
            events.Sum(item => item.Participants), events.Sum(item => item.Receipts), plan.Steps.Sum(step => checked((int)(step.MaximumAttempts ?? 1)) *
                (1 + (step.Hooks?.Count ?? 0))));
    }

    private static ExecutionTaskRetry? RetryCapacity(ExecutionPlanStep step)
    {
        if (step.Adapter is null || step.Tasks.Count == 0) return null;
        var binding = new StepEvidenceBinding(Placeholder, Placeholder, Placeholder, Placeholder, Placeholder, step.StepId,
            "Local\\NexusWorker-" + Placeholder.ToString("N"), Placeholder, int.MaxValue, Digest);
        var reference = new BlobReference($"blobs/plans/{Digest}.json", StrictJson.MaximumBytes, Digest);
        var ids = step.Tasks.Select(task => task.TaskId).ToImmutableArray();
        var path = "data/logs/runs/9999-12-31/23-59-59_" + new string('名', 32) + "_ffffffff/a99_256_" +
            new string('名', 32) + "_" + new string('名', 32) + "_main.log";
        var raw = new RawOutputReference(path, Placeholder, long.MaxValue, long.MaxValue, long.MaxValue, long.MaxValue,
            RawOutputCodec.MaximumObservedBytes, long.MaxValue, long.MaxValue, long.MaxValue, long.MaxValue, true, true,
            new string('x', 80), true);
        return new(binding, raw, reference, new(ids, ids));
    }

    private static void AddStep(List<(long Bytes, int Participants, int Receipts)> events, ExecutionPlanStep step)
    {
        Add(events, BindingSkipCodec.Participant(new(BindingSkipCodec.Format, 1, step.StepId,
            "execution_queue_dependency_not_successful", DateTimeOffset.MaxValue, int.MaxValue), step.ScriptId), null);
        if (step.Target is not null || step.Provider?.Launcher is not null)
            Add(events, TargetResult.Participant(new(TargetResult.FormatId, step.StepId, EngineOutcome.Unknown,
                "execution_android_shutdown_unverified"), step.ScriptId), null);
        var job = "Local\\NexusWorker-" + Placeholder.ToString("N");
        foreach (var stage in new[] { "registered", "closed" })
            Add(events, WriterIntentCodec.Participant(new(WriterIntentCodec.Format, 1, step.StepId, stage, job,
                Placeholder, int.MaxValue, stage == "closed" ? 922337203685477 : null), step.ScriptId), null);
        foreach (var _ in step.Hooks ?? [])
            for (var count = 0; count < ExecutionHookInputs.MaximumJournalEvents; count++)
                events.Add((ExecutionHookInputs.MaximumJournalEventBytes, 1, 0));
        var binding = new StepEvidenceBinding(Placeholder, Placeholder, Placeholder, Placeholder, Placeholder, step.StepId, job,
            Placeholder, int.MaxValue, Digest);
        if (step.Provider is not null)
            Add(events, ProviderTerminalCodec.Participant(new(ProviderTerminalCodec.Format, 1, binding,
                Placeholder, step.Provider.EntryId, JournalCapacityLimits.MaximumRevisions,
                new(EngineOutcome.Failed, new string('z', 80), ProviderProtocolState.MaximumEvents)), step.ScriptId), null);
        foreach (var stage in new[] { "observed", "observed", "collected" })
            Add(events, StepResultCodec.Participant(new(StepResultCodec.Format, 1, binding, stage,
                new($"blobs/plans/{Digest}.json", StrictJson.MaximumBytes, Digest), EngineOutcome.NotStarted, BusinessOutcome.NotApplicable,
                9007199254740991, new string('\uffff', 120)), step.ScriptId), null);
    }

    private static void AddFinalization(List<(long Bytes, int Participants, int Receipts)> events, ExecutionPlan plan)
    {
        var close = new DispatchCloseIntent(DispatchIntentCodec.Format, 1, Placeholder, Placeholder, Digest,
            Placeholder, Placeholder, Placeholder, new string('\uffff', 256), DispatchIntentCodec.BudgetReason);
        Add(events, DispatchIntentCodec.Participant(close, plan.Steps[0].ScriptId), null);
        var suffix = new ExecutionUndispatchedSteps(StepResultCodec.UndispatchedFormat, 1, Placeholder, Placeholder, Digest, Placeholder,
            DispatchIntentCodec.BudgetReason, plan.Steps.Select(step => step.StepId).ToImmutableArray());
        Add(events, StepResultCodec.UndispatchedParticipant(suffix, plan.Steps[0].ScriptId), null);
        var facts = new AttemptFacts(Placeholder, Placeholder, int.MaxValue, EngineOutcome.NotStarted, BusinessOutcome.NotApplicable,
            LifecycleOutcome.Interrupted, RecoveryOutcome.NotRequired, new string('\uffff', 120));
        var terminal = new AttemptResultIntent(AttemptResultCodec.Format, 1, Placeholder, Placeholder, Placeholder, Digest, "noEffectCancellation", facts);
        Add(events, AttemptResultCodec.Participant(terminal, plan.ResourceKeys[0]), AttemptResultCodec.Receipt(terminal, Timestamp));
        Add(events, null, Receipt("isolate-attempt", "unknown", new string('\uffff', 120)));
        Add(events, null, Receipt(new string('g', 80), "unknown", new string('\uffff', 120)));
    }

    private static JsonObject Receipt(string step, string effect, string reason) => new()
    {
        ["receiptId"] = Placeholder.ToString("D"), ["recordedAt"] = Timestamp, ["stepId"] = step, ["effect"] = effect, ["detailCode"] = reason
    };

    private static void Add(List<(long Bytes, int Participants, int Receipts)> events, JsonObject? participant, JsonObject? receipt)
    {
        var bytes = (participant is null ? 0 : JsonSerializer.SerializeToUtf8Bytes(participant).LongLength + 1) +
            (receipt is null ? 0 : JsonSerializer.SerializeToUtf8Bytes(receipt).LongLength + 1);
        events.Add((bytes, participant is null ? 0 : 1, receipt is null ? 0 : 1));
    }
}
