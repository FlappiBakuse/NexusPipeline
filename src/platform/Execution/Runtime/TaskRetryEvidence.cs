using System.Collections.Immutable;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed record ExecutionTaskRetry(StepEvidenceBinding PreviousBinding, RawOutputReference PreviousRaw,
    BlobReference PreviousObservation, AdapterRetryTasks Selection);

internal static class TaskRetryEvidence
{
    internal static bool TryCapture(AttemptWriterState state, string stepId, RuntimePayloadStore blobs,
        out ExecutionTaskRetry? retry)
    {
        retry = null;
        var step = state.Total.Steps.Single(step => step.StepId == stepId);
        if (step.Adapter is null) return true;
        var result = StepResultCodec.Read(state.Latest.Root, state.Total).Single(item => item.Binding.StepId == stepId);
        if (!result.IsCollected) throw ExecutionInvocationCodec.Invalid();
        var evidence = StepEvidenceCodec.Read(blobs, result.Binding, result.Latest.Artifact);
        if (evidence.TaskAdapter is null || evidence.RawOutput is null) return false;
        var observed = AdapterObservationCodec.Read(blobs, result.Binding, evidence.RawOutput, step, evidence.TaskAdapter, 0, null);
        AdapterRetryTasks selection;
        try { selection = AdapterRetryPolicy.Select(Tasks(step), observed.Observations, observed.ProposedRetry); }
        catch (ArgumentException error)
        {
            ExecutionFailureTrace.Record(blobs.Instance.InstanceId, state.Journal.OperationId, "task-retry-selection",
                new InvalidOperationException("execution_task_retry_selection_rejected", error));
            return false;
        }
        if (selection.Targets.IsEmpty || step.Provider is null && step.Tasks.Any(task => task.RepetitionLimit is not null &&
            selection.SelectedIds.Contains(task.TaskId, StringComparer.Ordinal) && task.Projection?.RepetitionSelector is null)) return false;
        retry = new(result.Binding, evidence.RawOutput, evidence.TaskAdapter, selection);
        return true;
    }

    internal static ExecutionTaskRetry? ForJob(RuntimeInstance instance, ContractReader contracts,
        ExecutionPlan total, StepEvidenceBinding binding)
        => ForJob(new OperationStateStore(instance, contracts).Read(binding.ParentJournalId), total, binding);

    private static ExecutionTaskRetry? ForJob(JournalDocument latest, ExecutionPlan total, StepEvidenceBinding binding)
    {
        if (latest.InstanceId != binding.InstanceId || latest.JournalId != binding.ParentJournalId ||
            latest.Kind != JournalKind.RunAttempt || latest.PlanDigest != binding.PlanDigest ||
            latest.Root.GetProperty("operationId").GetGuid() != binding.ParentOperationId)
            throw ExecutionInvocationCodec.Invalid();
        var view = ExecutionInvocationCodec.ForJob(latest.Root, total, binding.JobName);
        return ExecutionInvocationCodec.Read(view, total).LastOrDefault(item => item.StepId == binding.StepId)?.TaskRetry;
    }

    internal static void RequireInvocation(RuntimeInstance instance, ContractReader contracts, ExecutionPlan total,
        ExecutionAdapterObservation observation, JournalDocument? terminal)
    {
        var retry = terminal is null ? ForJob(instance, contracts, total, observation.Binding) : ForJob(terminal, total, observation.Binding);
        if (!Same(retry, observation.Retry)) throw ExecutionInvocationCodec.Invalid();
    }

    internal static ImmutableArray<AdapterTask> Tasks(ExecutionPlanStep step) =>
        step.Tasks.Select(TaskAdapterProtocol.ReadTask).ToImmutableArray();

    internal static string[] InvocationIds(ExecutionPlanStep step, ExecutionTaskRetry? retry) =>
        step.Tasks.Where(task => task.IsSelected && (retry is null ||
            retry.Selection.SelectedIds.Contains(task.TaskId, StringComparer.Ordinal) ||
            task.WorkflowRole == "cleanup" && task.Projection is null && task.RetrySafety == "safe"))
            .Select(task => task.TaskId).ToArray();

    internal static TaskDefinitionsRepetitionOffset[]? RepetitionOffsets(RuntimePayloadStore blobs, ExecutionPlanStep step, ExecutionTaskRetry? retry)
    {
        if (retry is null) return null;
        var previous = AdapterObservationCodec.Read(blobs, retry.PreviousBinding, retry.PreviousRaw, step, retry.PreviousObservation, 0, null);
        var offsets = AdapterRepetitionPolicy.Offsets(Tasks(step), previous.Observations, retry.Selection);
        return offsets.IsEmpty ? null : offsets.Select(item => new TaskDefinitionsRepetitionOffset
            { TaskId = item.TaskId, CompletedRepetitions = item.CompletedRepetitions }).ToArray();
    }

    internal static ImmutableArray<string> Selected(ExecutionPlanStep step, RunTaskRule rule, ExecutionTaskRetry? retry) =>
        retry is null ? ExecutionTaskProjection.InitialIds(step, rule).ToImmutableArray() :
            retry.Selection.SelectedIds.Where(id => rule.Declaration.AuthorizedIds.Contains(id, StringComparer.Ordinal)).ToImmutableArray();

    internal static RunTaskRule ApplySelection(RunTaskRule rule, AdapterRetryTasks selection, IReadOnlyList<TaskDefinitionsRepetitionOffset>? offsets)
    {
        var selected = selection.SelectedIds.Where(id => rule.Declaration.AuthorizedIds.Contains(id, StringComparer.Ordinal)).ToImmutableArray();
        var completed = offsets?.ToDictionary(item => item.TaskId, item => checked((int)item.CompletedRepetitions), StringComparer.Ordinal);
        return RunTaskPolicy.Freeze(rule with { SelectedIds = selected,
            Repetitions = rule.Repetitions.Select(item => item with { InvocationCount = RemainingCount(item) }).ToImmutableArray() });

        int RemainingCount(RunTaskRepetition item)
        {
            if (!selected.Contains(item.TaskId, StringComparer.Ordinal)) return item.OriginalCount;
            if (completed is null || !completed.TryGetValue(item.TaskId, out var count)) throw ExecutionInvocationCodec.Invalid();
            return item.OriginalCount - count;
        }
    }

    internal static bool Same(ExecutionTaskRetry? left, ExecutionTaskRetry? right) =>
        left is null ? right is null : right is not null && left with { Selection = right.Selection } == right &&
            Same(left.Selection, right.Selection);

    internal static bool Same(AdapterRetryTasks left, AdapterRetryTasks right) =>
        left.Targets.SequenceEqual(right.Targets) && left.SelectedIds.SequenceEqual(right.SelectedIds);
}
