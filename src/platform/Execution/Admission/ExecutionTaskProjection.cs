using System.Collections.Immutable;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal static class ExecutionTaskProjection
{
    internal static void RequireWriteAccess(AutomationScript script, AdapterPlanSource adapter, RuntimePayloadStore blobs)
    {
        var projections = adapter.Discovery.Tasks.Select(task => task.Projection).OfType<AdapterTaskProjection>()
            .GroupBy(projection => (projection.ResourceId, projection.RelativePath));
        var transformation = new ConfigurationTaskTransformation(blobs);
        foreach (var group in projections)
        {
            var declaration = script.AdapterResources.SingleOrDefault(resource =>
                resource.ResourceId == group.Key.ResourceId && resource.RelativePath == group.Key.RelativePath) ?? throw Invalid();
            var source = adapter.Configurations.SingleOrDefault(value => value.Address.ResourceId == declaration.ResourceId) ?? throw Invalid();
            var selectors = group.SelectMany(projection => projection.RepetitionSelector is { } repetition
                ? new[] { projection.Selector, repetition } : [projection.Selector]);
            transformation.RequireWriteAccess(source, declaration.RelativePath, declaration.Syntax, declaration.Access, selectors);
        }
    }

    internal static ImmutableArray<RunTaskRule> Rules(ExecutionPlan total, ExecutionPlanStep step,
        ConfigurationRevision source, RuntimePayloadStore blobs, ContractReader contracts)
    {
        if (step.Adapter is null) return [];
        var tasks = AdapterTaskPolicy.Freeze(step.Tasks.Select(TaskAdapterProtocol.ReadTask).ToImmutableArray());
        if (tasks.All(task => task.Projection is null)) return [];
        var reference = total.DefinitionBundle;
        var bundle = AttemptPlanReadScope.ReadDefinitions(blobs.Instance, total);
        using var input = bundle is null ? blobs.OpenVerified(new(reference.RelativePath, reference.SizeBytes, reference.Sha256)) : null;
        if (bundle is null)
        {
            var bytes = new byte[checked((int)input!.Length)]; input.ReadExactly(bytes);
            bundle = ExecutionPlanCodec.ReadDefinitions(bytes);
        }
        var script = NexusPipeline.Platform.Automation.BindingSourceCodec.Resolve(bundle, step);
        foreach (var task in tasks.Where(task => task.Projection is not null))
            if (!script.AdapterResources.Any(resource => resource.ResourceId == task.Projection!.ResourceId &&
                resource.RelativePath == task.Projection.RelativePath)) throw Invalid();
        var selected = tasks.Where(task => task.Projection?.ResourceId == source.Address.ResourceId).ToArray();
        if (selected.Length == 0) return [];
        var declaration = script.AdapterResources.Single(resource => resource.ResourceId == source.Address.ResourceId);
        var taskSource = new ConfigurationSelectorTasks(selected.Select(task =>
            new ConfigurationTaskTarget(task.TaskId, task.Projection!.Selector)).ToImmutableArray());
        var rule = new RunTaskRule(declaration.RelativePath, Enum.Parse<ConfigurationSyntax>(declaration.Syntax, true),
            ConfigurationSelectorProtocol.Read(declaration.Access), new(taskSource, selected.Select(task => task.TaskId).ToImmutableArray()),
            selected.Where(task => task.IsEnabled).Select(task => task.TaskId).ToImmutableArray())
        {
            Repetitions = selected.Where(task => task.Projection!.RepetitionSelector is not null).Select(task =>
                new RunTaskRepetition(task.TaskId, task.Projection!.RepetitionSelector!, task.RepetitionLimit!.Value, task.RepetitionLimit.Value)).ToImmutableArray()
        };
        return RunTaskPolicy.Freeze([rule]);
    }

    internal static IEnumerable<string> InitialIds(ExecutionPlanStep step, RunTaskRule rule) =>
        step.Tasks.Where(task => rule.Declaration.AuthorizedIds.Contains(task.TaskId, StringComparer.Ordinal) &&
            (task.Projection is null ? task.IsSelected : task.IsEnabled)).Select(task => task.TaskId);

    internal static void RequireValues(ExecutionPlanStep step, ImmutableArray<ConfigurationCapturedTasks> captured)
    {
        foreach (var task in step.Tasks.Where(task => task.Projection is not null))
        {
            var matching = captured.SingleOrDefault(item => item.Rule.Declaration.AuthorizedIds.Contains(task.TaskId, StringComparer.Ordinal));
            if (matching is not null && matching.Initial.Values[task.TaskId] != task.IsEnabled) throw Invalid();
        }
    }

    internal static void RequireRules(ExecutionPlanStep step, string resourceId, ImmutableArray<RunTaskRule> rules)
    {
        var tasks = step.Tasks.Where(task => task.Projection?.ResourceId == resourceId).ToArray();
        if (tasks.Length == 0) return;
        if (rules.Length != 1 || rules[0].Declaration.Source is not ConfigurationSelectorTasks source ||
            !rules[0].Declaration.AuthorizedIds.ToHashSet(StringComparer.Ordinal).SetEquals(tasks.Select(task => task.TaskId)) ||
            source.Targets.Length != tasks.Length) throw Invalid();
        foreach (var task in tasks)
        {
            var target = source.Targets.SingleOrDefault(target => target.TaskId == task.TaskId);
            if (target is null || task.Projection!.RelativePath != rules[0].RelativePath ||
                !target.Selector.Steps.SequenceEqual(ConfigurationSelectorProtocol.Read(task.Projection.Selector, false).Steps)) throw Invalid();
        }
    }

    internal static void RequireBoundRules(ExecutionPlan total, ExecutionPlanStep step, ConfigurationRevision source,
        ImmutableArray<RunTaskRule> actual, RuntimePayloadStore blobs, ContractReader contracts)
    {
        var expected = Rules(total, step, source, blobs, contracts);
        if (expected.IsEmpty) return;
        // lint-allow: PERF_NO_ROUNDTRIP_DEEP_EQUALS - Match provider rules against the independently frozen selection rules.
        if (expected.Length != actual.Length || expected.Where((rule, index) => !JsonElement.DeepEquals(
            JsonSerializer.SerializeToElement(rule with { SelectedIds = actual[index].SelectedIds }),
            JsonSerializer.SerializeToElement(actual[index] with { Repetitions = actual[index].Repetitions.Select(item =>
                item with { InvocationCount = item.OriginalCount }).ToImmutableArray() }))).Any()) throw Invalid();
    }

    private static IOException Invalid() => new("execution_task_projection_unbound");
}
