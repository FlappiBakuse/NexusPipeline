using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed record ExecutionStepInput(ExecutionPlanStep Step, IReadOnlyList<ExecutionPlanRootBindingsItem> Roots,
    IReadOnlyList<ExecutionPlanConfigurationSlotsItem> ConfigurationSlots);

internal static class ExecutionStepInputs
{
    internal static ExecutionStepInput Read(ExecutionSelectionItem item, IReadOnlyList<ConfigurationRevision> configurations, RuntimePayloadStore blobs, PlanInputLease inputs,
        ExecutionJudgementRuntime? judgementRuntime, PreparedMuMuDiscovery? targetDiscovery,
        NexusPipeline.Platform.Serialization.Protocol.EmulatorTargetFrozen? emulator, bool initialize)
    {
        if (item.Script.AdapterResources.IsEmpty)
            foreach (var entry in configurations.SelectMany(source => source.Tree.Entries).Where(entry => entry.Kind == FileObjectKind.File)
                .DistinctBy(entry => (entry.Sha256, entry.SizeBytes)))
                blobs.Verify(BlobReference.Content(entry.Sha256!, entry.SizeBytes));
        var roots = item.Roots.ToDictionary(root => root.Id);
        var wireRoots = new List<ExecutionPlanRootBindingsItem>();
        foreach (var root in roots.Values)
        {
            wireRoots.Add(new() { RootId = root.Id.ToString("D"), Path = root.Path, Identity = PlanInputLease.ReadDirectoryIdentity(root.Path) });
        }
        string Resolve(NexusPipeline.Core.Automation.AutomationPath path) =>
            PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(roots[path.RootId].Path, path.RelativePath));
        var executable = Resolve(item.Script.Executable);
        if (!File.Exists(executable)) throw new IOException("execution_image_missing");
        var workingDirectory = roots[item.Script.RootId].Path;
        var workingDirectoryIdentity = PlanInputLease.ReadDirectoryIdentity(workingDirectory);
        var step = new ExecutionPlanStep
        {
            Purpose = initialize ? "initialization" : null,
            StepId = item.StepId, ScriptId = item.Script.Id.ToString("D"),
            UserId = item.User.Id.ToString("D"), BindingId = item.Binding.Id.ToString("D"), EngineKind = "process", DependsOn = [],
            ExecutablePath = executable, Arguments = item.Script.Arguments,
            WorkingDirectory = workingDirectory, WorkingDirectoryIdentity = workingDirectoryIdentity,
            Tasks = [], SelectedTaskIds = [], ConfigurationTargets = item.Script.ConfigurationPaths.Select(Resolve).ToArray(),
            LogTargets = initialize ? [] : item.Script.LogPaths.Select((path, index) => ExecutionLogSelectors.Capture(index,
                ExecutionLogSelectors.Declaration(roots[path.RootId].Path, path.RelativePath))).ToArray(), UpdateConfigurationAtFinish = !initialize && item.Script.UpdateConfigurationAtFinish,
            JudgementWorker = initialize ? null : ExecutionJudgementImages.Capture(item.Script.Judgement, judgementRuntime),
            Target = initialize ? null : ExecutionTargetInputs.Capture(item.Script.Target, roots, blobs, blobs.Instance.InstanceId, targetDiscovery, emulator, inputs),
            Hooks = initialize ? null : ExecutionHookInputs.Read(item.Binding, workingDirectory, workingDirectoryIdentity, roots, inputs)
        };
        if (configurations.Count != step.ConfigurationTargets.Count) throw new IOException("execution_configuration_slots_unbound");
        var slots = configurations.Select((source, index) => new ExecutionPlanConfigurationSlotsItem
        {
            StepId = step.StepId, BindingId = source.Address.BindingId.ToString("D"), ResourceId = source.Address.ResourceId,
            TargetPath = step.ConfigurationTargets[index], ExpectedRevision = source.Revision
        }).ToArray();
        return new(step, wireRoots, slots);
    }
}
