using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal static class BindingOutputBudget
{
    internal static long MaximumForStep(ExecutionPlanStep step) => step.Target?.Kind == "android"
        ? AndroidControlSession.MaximumBindingRawBytes : RawOutputCodec.MaximumRecordedBytes;

    internal static long Remaining(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, StepEvidenceBinding binding)
    {
        var registered = new OperationRecoveryStore(database).ReadJournal(binding.ParentJournalId);
        var attempt = AttemptPreparedBinding.ReadPlan(instance, contracts, registered, null);
        var total = new ExecutionPlanCodec(instance, contracts, new(instance, contracts))
            .Read(AttemptPlanCodec.Reference(attempt.ExecutionPlan)).ReadWire();
        return MaximumForStep(total.Steps.Single(step => step.StepId == binding.StepId)) -
            Used(instance, database, contracts, attempt, total, binding.StepId);
    }

    internal static void RequireReplacement(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        AttemptWriterState state, StepEvidenceBinding binding, string role, BlobReference artifact)
    {
        var input = state.Total.Steps.Single(step => step.StepId == binding.StepId);
        if (input.Hooks is not { Count: > 0 } && input.Target?.Kind != "android") return;
        var blobs = new RuntimePayloadStore(instance, contracts);
        RawOutputReference? previousRaw;
        RawOutputReference? nextRaw;
        if (ExecutionBindingRoles.IsHook(role))
        {
            var prior = HookResultCodec.Read(state.Latest.Root, state.Total).SingleOrDefault(item => item.StepId == binding.StepId && item.Role == role);
            previousRaw = prior is null ? null : new HookEvidenceReader(instance, database, contracts).Read(binding, role, prior.Artifact, false).RawOutput;
            nextRaw = new HookEvidenceReader(instance, database, contracts).Read(binding, role, artifact, false).RawOutput;
        }
        else
        {
            var prior = StepResultCodec.Read(state.Latest.Root, state.Total).SingleOrDefault(item => item.Binding.StepId == binding.StepId);
            previousRaw = prior is null ? null : StepEvidenceCodec.Read(blobs, binding, prior.Latest.Artifact).RawOutput;
            nextRaw = StepEvidenceCodec.Read(blobs, binding, artifact).RawOutput;
        }
        var total = Used(instance, database, contracts, binding.ParentJournalId, binding.StepId) - Count(previousRaw) + Count(nextRaw);
        if (total > MaximumForStep(input)) throw new IOException("execution_binding_output_limit");

        long Count(RawOutputReference? raw) => raw is null ? 0 : RawOutputCodec.Read(blobs, binding, raw).Parts.Sum(part => part.Content.SizeBytes);
    }

    internal static long Used(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, Guid parentJournalId, string stepId)
    {
        var registered = new OperationRecoveryStore(database).ReadJournal(parentJournalId);
        var attempt = AttemptPreparedBinding.ReadPlan(instance, contracts, registered, null);
        var total = new ExecutionPlanCodec(instance, contracts, new(instance, contracts)).Read(AttemptPlanCodec.Reference(attempt.ExecutionPlan)).ReadWire();
        return Used(instance, database, contracts, attempt, total, stepId);
    }

    internal static long Used(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        RunAttemptPlan attempt, ExecutionPlan total, string stepId)
    {
        var parentJournalId = Guid.Parse(attempt.JournalId);
        var document = new OperationStateStore(instance, contracts).Read(parentJournalId);
        return UsedCore(instance, database, contracts, attempt, total, document, null, stepId);
    }

    internal static long UsedFromValidatedRead(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        RegisteredJournal registered, RunAttemptPlan attempt, ExecutionPlan total, JournalDocument latest, string stepId) =>
        UsedCore(instance, database, contracts, attempt, total, latest, registered, stepId);

    private static long UsedCore(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        RunAttemptPlan attempt, ExecutionPlan total, JournalDocument document, RegisteredJournal? registered, string stepId)
    {
        var blobs = new RuntimePayloadStore(instance, contracts);
        long used = 0;
        foreach (var hook in HookResultCodec.ReadHistory(document.Root, total).Where(item => item.StepId == stepId))
        {
            var reader = new HookEvidenceReader(instance, database, contracts);
            var value = registered is null ? reader.Read(hook.Binding, hook.Role, hook.Artifact, verifyContents: false) :
                reader.ReadFromValidatedContext(hook.Binding, hook.Role, hook.Artifact,
                    new StepEvidenceReader(instance, database, contracts).ContextFromValidatedRead(
                        hook.Binding, registered, attempt, total, document, hook.Role), verifyContents: false);
            if (value.RawOutput is { } raw) used += Count(hook.Binding, raw);
        }
        foreach (var main in ExecutionInvocationCodec.Views(document.Root).SelectMany(view => StepResultCodec.Read(view, total))
            .Where(item => item.Binding.StepId == stepId).GroupBy(item => item.Binding.JobName).Select(group => group.Last()))
        {
            var value = StepEvidenceCodec.Read(blobs, main.Binding, main.Latest.Artifact);
            if (value.RawOutput is { } raw) used += Count(main.Binding, raw);
        }
        if (used > MaximumForStep(total.Steps.Single(step => step.StepId == stepId)))
            throw new IOException("execution_binding_output_limit");
        return used;

        long Count(StepEvidenceBinding binding, RawOutputReference raw) =>
            RawOutputCodec.Read(blobs, binding, raw).Parts.Sum(part => part.Content.SizeBytes);
    }
}
