using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using NexusPipeline.Core.Settings;

namespace NexusPipeline.Core.Execution;

public sealed record ExecutionRetrySurface(ProviderRetryDeclaration? Provider, int MaximumAttempts,
    bool HasHooks, bool HasTarget, bool HasScriptJudgement, bool HasManagedConfiguration, bool HasRetainedLauncher)
{
    public ImmutableArray<RetryHookDeclaration> Hooks { get; init; } = [];
}

public static class RetryAuthorityPolicy
{
    public static FrozenRetryPolicy Capture(Guid runId, IReadOnlyList<ExecutionRetrySurface> surfaces,
        AutomaticRetryPreferences approval, DateTimeOffset deadlineUtc)
    {
        ArgumentNullException.ThrowIfNull(surfaces); ArgumentNullException.ThrowIfNull(approval);
        var saved = surfaces.ToArray();
        if (runId == Guid.Empty || deadlineUtc == default || deadlineUtc.Offset != TimeSpan.Zero ||
            saved.Length is < 1 or > 4096 || saved.Any(item => item is null || item.MaximumAttempts is < 1 or > 99) ||
            approval.BackoffSeconds is < 0 or > 86400) throw new ArgumentException("execution_retry_surface_invalid");
        foreach (var item in saved) _ = ExecutionProviderPolicy.FreezeRetry(item.Provider);
        var safe = RetryHookPolicy.Describe(saved).Safety == RetrySafety.Safe;
        return new(safe ? RetrySafety.Safe : RetrySafety.Unknown, approval.Enabled,
            safe ? saved.Min(item => item.MaximumAttempts) : 1, deadlineUtc,
            TimeSpan.FromSeconds(safe ? approval.BackoffSeconds : 0), runId.ToString("D"));
    }

    public static string BindingKey(Guid runId, string stepId)
    {
        if (runId == Guid.Empty || string.IsNullOrWhiteSpace(stepId) || stepId.Length > 120 || stepId.Any(char.IsControl))
            throw new ArgumentException("execution_retry_business_identity_invalid");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            "nexus.execution.business/1/" + runId.ToString("D") + "/" + stepId)));
    }
}

public sealed record RetryHookDeclaration(ExecutionHookRole Role, bool OnceAfterSuccess, bool FinalOnly);
public enum RetryHookDisposition { Collected, InheritedSuccess, Deferred, NotDispatched }
public sealed record RetryHookFact(ExecutionHookRole Role, RetryHookDisposition Disposition, EngineOutcome Engine);
public sealed record RetryAuthorityDescription(RetrySafety Safety, string Scope, string ReasonCode);

public static class RetryHookPolicy
{
    public static RetryAuthorityDescription Describe(IReadOnlyList<ExecutionRetrySurface> surfaces)
    {
        ArgumentNullException.ThrowIfNull(surfaces);
        if (surfaces.Count == 0) throw new ArgumentException("execution_retry_surface_invalid");
        foreach (var surface in surfaces)
        {
            ArgumentNullException.ThrowIfNull(surface);
            if (surface.Hooks.IsDefault || surface.Hooks.Length > 2 || surface.Hooks.Any(hook => hook is null || !Enum.IsDefined(hook.Role)) ||
                surface.Hooks.Select(hook => hook.Role).Distinct().Count() != surface.Hooks.Length ||
                !surface.Hooks.Select(hook => hook.Role).SequenceEqual(surface.Hooks.Select(hook => hook.Role).Order()) ||
                surface.Hooks.Any(hook => hook.Role == ExecutionHookRole.Pre ? hook.FinalOnly : hook.OnceAfterSuccess))
                throw new ArgumentException("execution_retry_hook_declaration_invalid");
        }
        if (surfaces.Any(surface => surface.Provider is null || surface.HasTarget || surface.HasScriptJudgement || surface.HasRetainedLauncher))
            return new(RetrySafety.Unknown, "none", "retry_effects_unverified");
        if (surfaces.Any(surface => surface.HasHooks != !surface.Hooks.IsEmpty ||
            surface.Hooks.Any(hook => hook.Role == ExecutionHookRole.Pre ? !hook.OnceAfterSuccess : !hook.FinalOnly)))
            return new(RetrySafety.Unknown, "none", "retry_hook_effects_unverified");
        if (surfaces.Count != 1 && surfaces.Any(surface => surface.Hooks.Any(hook => hook.Role == ExecutionHookRole.Post)))
            return new(RetrySafety.Unknown, "none", "retry_hook_finality_unverified");
        return new(RetrySafety.Safe, surfaces.Any(surface => surface.HasHooks) ? "once-pre-final-post" : "whole-worker",
            "retry_authority_verified");
    }

    public static bool CanRetry(IReadOnlyList<RetryHookDeclaration> declarations, IReadOnlyList<RetryHookFact> facts)
    {
        ArgumentNullException.ThrowIfNull(declarations); ArgumentNullException.ThrowIfNull(facts);
        if (facts.Any(fact => fact is null || !Enum.IsDefined(fact.Role) || !Enum.IsDefined(fact.Disposition) ||
                !Enum.IsDefined(fact.Engine) || fact.Engine == EngineOutcome.Running) ||
            facts.Select(fact => fact.Role).Distinct().Count() != facts.Count ||
            facts.Any(fact => !declarations.Any(declaration => declaration.Role == fact.Role)))
            throw new ArgumentException("execution_retry_hook_facts_invalid");
        return declarations.All(declaration =>
        {
            var fact = facts.SingleOrDefault(item => item.Role == declaration.Role);
            if (declaration.Role == ExecutionHookRole.Pre)
                return declaration.OnceAfterSuccess && (fact is { Engine: EngineOutcome.Succeeded,
                    Disposition: RetryHookDisposition.Collected or RetryHookDisposition.InheritedSuccess } ||
                    fact is { Engine: EngineOutcome.NotStarted,
                    Disposition: RetryHookDisposition.Collected or RetryHookDisposition.NotDispatched });
            return declaration.FinalOnly && (fact is null || fact is { Engine: EngineOutcome.NotStarted,
                Disposition: RetryHookDisposition.Deferred or RetryHookDisposition.NotDispatched or RetryHookDisposition.Collected });
        });
    }
}

public enum ExecutionHookRole { Pre, Post }
public sealed record HookEngineFact(ExecutionHookRole Role, EngineOutcome Engine, string ReasonCode);
public sealed record ExecutionHookComposition(ExecutionStepFact Primary, ImmutableArray<HookEngineFact> Hooks,
    ExecutionStepFact Combined);

public static class HookFactsPolicy
{
    public static ExecutionHookComposition Compose(ExecutionStepFact primary, IReadOnlyList<HookEngineFact> hooks)
    {
        ArgumentNullException.ThrowIfNull(primary); ArgumentNullException.ThrowIfNull(hooks);
        var frozen = hooks.ToImmutableArray();
        if (string.IsNullOrWhiteSpace(primary.StepId) || primary.StepId.Length > 120 || primary.StepId.Any(char.IsControl) ||
            !Enum.IsDefined(primary.Business) || !Reason(primary.ReasonCode) || frozen.Length > 2 ||
            frozen.Any(hook => hook is null || !Enum.IsDefined(hook.Role) || !Reason(hook.ReasonCode)) ||
            frozen.Select(hook => hook.Role).Distinct().Count() != frozen.Length ||
            !frozen.Select(hook => hook.Role).SequenceEqual(frozen.Select(hook => hook.Role).Order()) ||
            primary.Engine == EngineOutcome.NotStarted && primary.Business is BusinessOutcome.Succeeded or BusinessOutcome.Partial or BusinessOutcome.Failed)
            throw new ArgumentException("execution_hook_facts_invalid");
        var engine = AttemptFactsPolicy.AggregateEngine(new[] { primary.Engine }.Concat(frozen.Select(hook => hook.Engine)).ToArray());
        var decisive = frozen.FirstOrDefault(hook => hook.Engine == engine && engine is EngineOutcome.Unknown or EngineOutcome.Failed or EngineOutcome.Cancelled);
        var combined = primary with { Engine = engine, ReasonCode = decisive?.ReasonCode ?? primary.ReasonCode };
        return new(primary with { }, frozen, combined);
    }

    private static bool Reason(string? value) => value is { Length: >= 1 and <= 80 } &&
        value[0] is >= 'a' and <= 'z' && value.All(character => character is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');
}
