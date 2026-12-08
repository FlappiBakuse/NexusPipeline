using System.Collections.Immutable;
using NexusPipeline.Core.Execution;
using NexusPipeline.Extensibility.Protocol;

namespace NexusPipeline.Platform.Execution;

internal static class ExecutionBindingRoles
{
    internal static ImmutableArray<string> Required(ExecutionPlanStep step)
    {
        var roles = ImmutableArray.CreateBuilder<string>();
        if (step.Hooks?.Any(hook => hook.Role == "preHook") == true) roles.Add("preHook");
        roles.Add("process");
        if (step.Hooks?.Any(hook => hook.Role == "postHook") == true) roles.Add("postHook");
        return roles.ToImmutable();
    }

    internal static bool IsHook(string role) => role is "preHook" or "postHook";
    internal static string[] DispatchedSteps(IReadOnlyList<StepWriterState> jobs) =>
        jobs.Select(job => job.StepId).Distinct(StringComparer.Ordinal).ToArray();

    internal static ExecutionPlanHook Hook(ExecutionPlanStep step, string role) =>
        step.Hooks?.SingleOrDefault(hook => hook.Role == role) ?? throw new IOException("execution_hook_declaration_unbound");

    internal static (string Path, string Sha256) Image(ExecutionPlanStep step, string role) => role switch
    {
        "process" => (step.ExecutablePath, step.ImageSha256 ?? string.Empty),
        "preHook" or "postHook" => (Hook(step, role).Command.Path, Hook(step, role).Command.Sha256),
        _ => throw new IOException("execution_writer_role_unbound")
    };

    internal static bool IsComplete(AttemptJournalView journal, ExecutionPlan total, string stepId,
        ImmutableArray<StepWriterState>? knownJobs, IReadOnlyDictionary<string, StepResultState>? knownResults)
    {
        var step = total.Steps.Single(step => step.StepId == stepId);
        if (BindingSkipCodec.Read(journal, total).Any(item => item.StepId == stepId)) return true;
        var jobs = (knownJobs ?? WriterIntentCodec.ReadJobs(journal, total)).Where(job => job.StepId == stepId).ToArray();
        var suppressed = BindingSuppressionCodec.Read(journal, total).SingleOrDefault(item => item.StepId == stepId);
        if (jobs.Any(job => job.ClosedElapsedMilliseconds is null)) return false;
        var represented = jobs.Select(job => job.Role).Concat(suppressed?.Roles ?? []).Concat(RetryHookCodec.ResolvedRoles(journal, total, stepId)).ToHashSet(StringComparer.Ordinal);
        if (!represented.SetEquals(Required(step))) return false;
        var main = jobs.SingleOrDefault(job => job.Role == "process");
        if (main is not null && !(knownResults is null
                ? StepResultCodec.Read(journal, total).Any(result => result.Binding.StepId == stepId && result.IsCollected)
                : knownResults.TryGetValue(stepId, out var result) && result.IsCollected)) return false;
        var hooks = HookResultCodec.Read(journal, total);
        return jobs.Where(job => IsHook(job.Role)).All(job => hooks.Any(result => result.StepId == stepId && result.Role == job.Role));
    }

    internal static ExecutionStepFact Combine(AttemptJournalView journal, ExecutionPlan total, ExecutionStepCompletion item, string? totalPlanSha256)
    {
        var skipped = BindingSkipCodec.Read(journal, total).SingleOrDefault(value => value.StepId == item.StepId);
        if (skipped is not null) return BindingSkipCodec.Fact(skipped);
        var main = item.Result is { } result
            ? new ExecutionStepFact(item.StepId, result.Latest.Engine, result.Latest.Business, result.Latest.ReasonCode)
            : new(item.StepId, EngineOutcome.NotStarted, BusinessOutcome.Unverified, item.NotDispatchedReason ?? "execution_primary_not_dispatched");
        if (main.Engine == EngineOutcome.Failed && main.Business == BusinessOutcome.Succeeded)
            main = main with { ReasonCode = "execution_business_succeeded" };
        var providerStep = total.Steps.Single(step => step.StepId == item.StepId);
        if (providerStep.Provider is not null)
        {
            var terminal = ProviderTerminalCodec.Read(journal, total).SingleOrDefault(value => value.Binding.StepId == item.StepId);
            main = ProviderFactsPolicy.Compose(main, terminal?.Decision, item.Result?.Latest.Engine != EngineOutcome.NotStarted &&
                item.Result is not null);
        }
        if (TargetResult.Read(journal, item.StepId) is { } target &&
            AttemptFactsPolicy.AggregateEngine([main.Engine, target.Engine]) != main.Engine)
            main = main with { Engine = target.Engine, ReasonCode = target.Reason };
        var hooks = HookResultCodec.Read(journal, total).Where(hook => hook.StepId == item.StepId).Select(hook =>
            new HookEngineFact(hook.Role == "preHook" ? ExecutionHookRole.Pre : ExecutionHookRole.Post, hook.Engine, hook.ReasonCode)).ToImmutableArray();
        hooks = hooks.AddRange(RetryHookCodec.Read(journal, total).Where(hook => hook.StepId == item.StepId && hook.Role == "preHook")
            .Select(_ => new HookEngineFact(ExecutionHookRole.Pre, EngineOutcome.Succeeded, "execution_pre_hook_inherited")));
        hooks = hooks.OrderBy(hook => hook.Role).ToImmutableArray();
        var combined = hooks.IsEmpty ? main : HookFactsPolicy.Compose(main, hooks).Combined;
        return BindingTimeoutCodec.Read(journal, total).Any(timeout => timeout.StepId == item.StepId)
            ? combined with { Engine = EngineOutcome.Failed, ReasonCode = BindingTimeoutCodec.Reason } : combined;
    }
}
