using System.Collections.Immutable;
using NexusPipeline.Core.Automation;

namespace NexusPipeline.Core.Execution;

public sealed record FrozenCompletionIntent(Guid RunId, Guid AttemptId, Guid QueueId, long QueueRevision,
    AutomationCompletionAction Action, string PlanDigest, string SourceReceiptDigest);
public sealed record CompletionActionDecision(bool IsEligible, string ReasonCode, TimeSpan Countdown);
public sealed record CompletionActionGroup(AutomationCompletionAction Action, ImmutableArray<FrozenCompletionIntent> Intents);

public static class CompletionActionPolicy
{
    public static CompletionActionDecision Evaluate(FrozenCompletionIntent intent, AttemptReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(intent); ArgumentNullException.ThrowIfNull(receipt);
        if (!Valid(intent) || receipt.Facts.RunId != intent.RunId || receipt.Facts.AttemptId != intent.AttemptId ||
            receipt.PlanDigest != intent.PlanDigest || receipt.SourceReceiptDigest != intent.SourceReceiptDigest)
            throw new ArgumentException("completion_intent_unbound");
        if (intent.Action == AutomationCompletionAction.None) return new(false, "completion_none", TimeSpan.Zero);
        if (receipt.Facts.Lifecycle != LifecycleOutcome.Completed)
            return new(false, "completion_lifecycle_not_completed", TimeSpan.Zero);
        if (receipt.Facts.Recovery is not (RecoveryOutcome.NotRequired or RecoveryOutcome.Restored))
            return new(false, "completion_recovery_pending", TimeSpan.Zero);
        // A business failure does not undo a completed, fully restored execution.
        return new(true, "completion_eligible", intent.Action == AutomationCompletionAction.Exit ? TimeSpan.Zero : TimeSpan.FromSeconds(60));
    }

    public static CompletionActionGroup Combine(IReadOnlyList<FrozenCompletionIntent> intents)
    {
        ArgumentNullException.ThrowIfNull(intents);
        var frozen = intents.ToImmutableArray();
        if (frozen.IsDefaultOrEmpty || frozen.Length > 4096 || frozen.Any(intent => intent is null || !Valid(intent)) ||
            frozen.Select(intent => intent.RunId).Distinct().Count() != frozen.Length)
            throw new ArgumentException("completion_group_invalid");
        var actions = frozen.Where(intent => intent.Action != AutomationCompletionAction.None).Select(intent => intent.Action).Distinct().ToArray();
        if (actions.Length > 1) throw new InvalidOperationException("completion_action_conflict");
        return new(actions.SingleOrDefault(), frozen);
    }

    public static bool CanCancel(AutomationCompletionAction action)
    {
        if (!Enum.IsDefined(action)) throw new ArgumentException("completion_action_invalid");
        return action is AutomationCompletionAction.Shutdown or AutomationCompletionAction.Hibernate or AutomationCompletionAction.Restart;
    }

    private static bool Valid(FrozenCompletionIntent intent) => intent.RunId != Guid.Empty && intent.AttemptId != Guid.Empty && intent.QueueId != Guid.Empty &&
        intent.QueueRevision is >= 1 and <= 9007199254740991 && Enum.IsDefined(intent.Action) && Digest(intent.PlanDigest) && Digest(intent.SourceReceiptDigest);

    private static bool Digest(string value) => value is { Length: 64 } && value.All(character => character is >= 'a' and <= 'f' or >= '0' and <= '9');
}

public sealed record CompletionAuthorizationSource(FrozenCompletionIntent Intent, string SubjectId);

public sealed class CompletionAuthorizationContext
{
    public CompletionActionGroup Frozen { get; }
    public ImmutableArray<CompletionAuthorizationSource> Sources { get; }

    private CompletionAuthorizationContext(CompletionActionGroup frozen, ImmutableArray<CompletionAuthorizationSource> sources)
    { Frozen = frozen; Sources = sources; }

    public static CompletionAuthorizationContext Create(CompletionActionGroup frozen,
        IReadOnlyList<CompletionAuthorizationSource> sources)
    {
        ArgumentNullException.ThrowIfNull(frozen); ArgumentNullException.ThrowIfNull(sources);
        if (sources.Any(item => item is null || item.Intent is null)) throw new ArgumentException("completion_authorization_context_unbound");
        var ordered = sources.OrderBy(item => item.Intent.RunId).ToImmutableArray();
        var actual = CompletionActionPolicy.Combine(ordered.Select(item => item.Intent).ToArray());
        if (actual.Action != frozen.Action || !actual.Intents.SequenceEqual(frozen.Intents.OrderBy(item => item.RunId)) ||
            ordered.Any(item => string.IsNullOrWhiteSpace(item.SubjectId) || item.SubjectId.Length > 512 ||
                item.SubjectId != item.SubjectId.Trim() || item.SubjectId.Any(char.IsControl)))
            throw new ArgumentException("completion_authorization_context_unbound");
        return new(actual, ordered);
    }

    public bool Matches(CompletionAuthorizationContext other) =>
        other is not null && Frozen.Action == other.Frozen.Action && Sources.SequenceEqual(other.Sources);
}

public interface ICompletionLocalAuthorization
{
    Task<bool> RequestApprovalAsync(CompletionAuthorizationContext context, CancellationToken cancellation);
    bool IsApproved(CompletionAuthorizationContext context);
    T UseApproved<T>(CompletionAuthorizationContext context, Func<T> effect);
    void Forget(CompletionAuthorizationContext context);
    void ObserveTerminal(AttemptReceipt receipt);
    void Revoke();
}

public interface IHostCompletionExit
{
    void RequestExit();
}

public enum CompletionEffectPhase { Prepared, Countdown, Entered, Accepted, Cancelling, Cancelled, Failed, Unknown }
public sealed record CompletionActionSnapshot(Guid OperationId, string SubjectId, CompletionActionGroup Frozen,
    CompletionEffectPhase Phase, DateTimeOffset AcceptedAtUtc, DateTimeOffset NotBeforeUtc, string? ReasonCode);

public interface IPreparedCompletionAction : IDisposable
{
    CompletionActionSnapshot Snapshot { get; }
}

public interface ICompletionActionStore
{
    IPreparedCompletionAction? Prepare(Guid operationId, string subject, IReadOnlyList<FrozenCompletionIntent> intents);
    CompletionActionSnapshot? Read(Guid operationId, string subject);
}

public interface ICompletionActionEffects
{
    // The platform accepts only its own reservation, backed by current lifecycle/recovery and local authorization.
    Task ExecuteAsync(IPreparedCompletionAction action, CancellationToken cancellation);
    Task CancelAsync(Guid operationId, string subject, CancellationToken cancellation);
}
