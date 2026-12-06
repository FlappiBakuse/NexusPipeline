using System.Collections.Immutable;
using NexusPipeline.Core.Operations;

namespace NexusPipeline.Core.Automation;

public enum AutomationTargetKind { Pc, Android }
public enum AutomationPcReadiness { Process, VisibleWindow }

public sealed record AutomationTarget(AutomationTargetKind Kind, bool LaunchByHost, int WaitSeconds,
    bool ForceCloseAtEnd, AutomationPcTarget? Pc, AutomationAndroidTarget? Android)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public int ReadinessWaitSeconds => Android?.WaitSeconds ?? WaitSeconds;
}
public sealed record AutomationPcTarget(AutomationPath LaunchExecutable, ImmutableArray<string> Arguments,
    AutomationPath ReadyExecutable, AutomationPcReadiness ReadinessMode);
public sealed record AutomationAndroidTarget(Guid EmulatorInstanceId, int WaitSeconds, string? Package = null);

public static class AutomationTargetPolicy
{
    public static IEnumerable<AutomationPath> Paths(AutomationTarget? target) => target?.Kind switch
    {
        AutomationTargetKind.Pc when target.Pc is { } pc => [pc.LaunchExecutable, pc.ReadyExecutable],
        _ => []
    };

    public static void Validate(AutomationTarget? target, IReadOnlySet<Guid> roots)
    {
        if (target is null) return;
        if (!Enum.IsDefined(target.Kind) || target.ReadinessWaitSeconds is < 0 or > 604800 ||
            (target.Kind == AutomationTargetKind.Pc) != (target.Pc is not null) ||
            (target.Kind == AutomationTargetKind.Android) != (target.Android is not null)) Reject();
        foreach (var path in Paths(target))
            if (path is null || !roots.Contains(path.RootId) || !AutomationCatalogPolicy.RelativePath(path.RelativePath) ||
                path.RelativePath.IndexOfAny(['*', '?', '{', '}']) >= 0) Reject();
        if (target.Pc is { } pc)
        {
            if (!Enum.IsDefined(pc.ReadinessMode) || !Arguments(pc.Arguments) ||
                Extension(pc.LaunchExecutable) is not ("exe" or "cmd" or "bat" or "com" or "ps1") ||
                Extension(pc.ReadyExecutable) != "exe") Reject();
        }
        if (target.Android is { } android && (android.EmulatorInstanceId == Guid.Empty ||
            !string.IsNullOrEmpty(android.Package) && !ValidPackage(android.Package))) Reject();
    }

    public static AutomationTarget? Freeze(AutomationTarget? target) => target is null ? null : target with
    {
        Pc = target.Pc is not { } pc ? null : pc with
        {
            LaunchExecutable = pc.LaunchExecutable with { }, ReadyExecutable = pc.ReadyExecutable with { },
            Arguments = pc.Arguments.Select(value => value).ToImmutableArray()
        }
    };

    private static bool Arguments(ImmutableArray<string> values) => !values.IsDefault && values.Length <= 128 &&
        values.All(value => value is not null && value.Length <= 4096 && !value.Contains('\0'));
    private static string Extension(AutomationPath path) => path.RelativePath[(path.RelativePath.LastIndexOf('.') + 1)..].ToLowerInvariant();
    private static bool ValidPackage(string value) => value is { Length: >= 3 and <= 256 } && value.Contains('.') &&
        char.IsAsciiLetter(value[0]) && value.Split('.').All(part => part.Length > 0 &&
            part.All(character => char.IsAsciiLetterOrDigit(character) || character == '_'));
    private static void Reject() => throw new AutomationDefinitionException("automation_target_invalid");
}

public sealed record AutomationChangeResult(Guid OperationId, long CatalogRevision, bool IsNew)
{
    public ImmutableArray<Guid> CleanupJournalIds { get; init; } = [];
}

public interface IAutomationDefinitionStore
{
    AutomationCatalog Read();
    AutomationChangeResult Commit(OperationIdentity operation, AutomationChanges changes, DateTimeOffset acceptedAt);
}
