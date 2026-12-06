using NexusPipeline.Core.Configuration;
using System.Collections.Immutable;

namespace NexusPipeline.Core.Automation;

public enum AutomationKind { Generic, Specialized }
public enum AutomationRootKind { Script, External }
public enum AutomationJudgementLanguage { Keywords, JavaScript, Python }
public enum AutomationCompletionAction { None, Shutdown, Hibernate, Restart, Exit }
public enum AutomationDefinitionKind { Root, Script, User, Binding, Queue, Schedule, EmulatorGroup, EmulatorInstance }

public sealed record AutomationPath(Guid RootId, string RelativePath);
public sealed record AutomationAdapterResource(string ResourceId, int DeclarationIndex, string RelativePath, long DefinitionRevision,
    ConfigurationSyntax Syntax, ConfigurationDocumentAccess Access);
public sealed record AutomationLimits(int MaximumAttempts, int StallTimeoutSeconds, int TotalTimeoutSeconds);
public sealed record AutomationJudgement(AutomationJudgementLanguage Language, ImmutableArray<string> SuccessKeywords,
    ImmutableArray<string> FailureKeywords, string? Script);
public sealed record AutomationRoot(Guid Id, long Revision, string Name, AutomationRootKind Kind, string Path);
public sealed record AutomationScript(Guid Id, long Revision, string Name, AutomationKind Kind, Guid RootId,
    string? ExtensionId, AutomationPath Executable, ImmutableArray<string> Arguments,
    ImmutableArray<AutomationPath> ConfigurationPaths, ImmutableArray<AutomationPath> LogPaths,
    AutomationLimits Limits, AutomationJudgement Judgement)
{
    public int Order { get; init; }
    public AutomationTarget? Target { get; init; }
    public ImmutableArray<AutomationAdapterResource> AdapterResources { get; init; } = [];
    public bool UpdateConfigurationAtFinish { get; init; } = true;
}
public sealed record AutomationUser(Guid Id, long Revision, string Name, int Order)
{
    public string Notes { get; init; } = "";
    public string Avatar { get; init; } = "";
    public AutomationBindingOverrides BindingOverrides { get; init; } = new();
}
public sealed record AutomationHook(AutomationPath Executable, ImmutableArray<string> Arguments);
public sealed record AutomationBinding(Guid Id, long Revision, Guid UserId, Guid ScriptId, bool IsEnabled, int Priority)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BindingScriptSource? Source { get; init; }
    public int RunDays { get; init; } = -1;
    public int MaximumSuccessfulRunsPerDay { get; init; } = -1;
    public AutomationHook? PreHook { get; init; }
    public AutomationHook? PostHook { get; init; }
    public bool PreOnceAfterSuccess { get; init; }
    public bool PostFinalOnly { get; init; }
    public bool NotifyEnabled { get; init; } = true;
    public ImmutableArray<Guid> NotificationTaskIds { get; init; } = [];
}
public sealed record AutomationQueue(Guid Id, long Revision, string Name, ImmutableArray<Guid> ScriptIds,
    AutomationCompletionAction CompletionAction)
{
    public int Order { get; init; }
    public ImmutableArray<AutomationQueueDependency> SuccessDependencies { get; init; } = [];
    public bool RunOnStartup { get; init; }
    public bool ScheduleEnabled { get; init; } = true;
    public bool NotifyEnabled { get; init; }
    public ImmutableArray<Guid> NotificationTaskIds { get; init; } = [];
}
public sealed record AutomationSchedule(Guid Id, long Revision, Guid QueueId, bool IsEnabled, string TimeZoneId,
    ImmutableArray<int> Weekdays, int LocalMinute)
{
    public int Order { get; init; }
}

public sealed record AutomationCatalog(long Revision, ImmutableArray<AutomationRoot> Roots,
    ImmutableArray<AutomationScript> Scripts, ImmutableArray<AutomationUser> Users,
    ImmutableArray<AutomationBinding> Bindings, ImmutableArray<AutomationQueue> Queues,
    ImmutableArray<AutomationSchedule> Schedules)
{
    public ImmutableArray<EmulatorGroup> EmulatorGroups { get; init; } = [];
    public ImmutableArray<ManagedEmulatorInstance> EmulatorInstances { get; init; } = [];
    public ImmutableArray<string> RemovedEmulatorKeys { get; init; } = [];

    public static AutomationCatalog Empty { get; } = new(0, [], [], [], [], [], []);
}

public sealed record RemoveAutomationDefinition(AutomationDefinitionKind Kind, Guid Id, long ExpectedRevision);
public sealed record AutomationChanges(long ExpectedCatalogRevision, ImmutableArray<AutomationRoot> Roots,
    ImmutableArray<AutomationScript> Scripts, ImmutableArray<AutomationUser> Users,
    ImmutableArray<AutomationBinding> Bindings, ImmutableArray<AutomationQueue> Queues,
    ImmutableArray<AutomationSchedule> Schedules, ImmutableArray<RemoveAutomationDefinition> Removed)
{
    public ImmutableArray<EmulatorGroup> EmulatorGroups { get; init; } = [];
    public ImmutableArray<ManagedEmulatorInstance> EmulatorInstances { get; init; } = [];
    public ImmutableArray<DiscoveredEmulator> MergeEmulators { get; init; } = [];
    public bool RestoreRemovedEmulators { get; init; }
}

public sealed class AutomationConflictException() : Exception("automation_revision_conflict");
public sealed class AutomationDefinitionException(string code) : Exception(code);

public sealed record AutomationGeneralOverride(bool SyncEnabled, bool IsEnabled, int RunDays, int MaximumSuccessfulRunsPerDay);
public sealed record AutomationNotificationOverride(bool SyncEnabled, bool NotifyEnabled, ImmutableArray<Guid> NotificationTaskIds);
public sealed record AutomationAdvancedOverride(bool SyncEnabled, AutomationHook? PreHook, AutomationHook? PostHook,
    bool PreOnceAfterSuccess, bool PostFinalOnly);
public sealed record AutomationBindingOverrides
{
    public AutomationGeneralOverride General { get; init; } = new(false, true, -1, -1);
    public AutomationNotificationOverride Notification { get; init; } = new(false, true, []);
    public AutomationAdvancedOverride Advanced { get; init; } = new(false, null, null, false, false);
}
public sealed record AutomationQueueDependency(Guid ScriptId, ImmutableArray<Guid> RequiredScriptIds);

public static class AutomationBindingPolicy
{
    public static AutomationBinding Resolve(AutomationUser user, AutomationBinding raw) => Resolve(user.BindingOverrides, raw);

    public static AutomationBinding Resolve(AutomationBindingOverrides overrides, AutomationBinding raw)
    {
        var result = raw with { };
        if (overrides.General.SyncEnabled)
            result = result with { IsEnabled = overrides.General.IsEnabled, RunDays = overrides.General.RunDays,
                MaximumSuccessfulRunsPerDay = overrides.General.MaximumSuccessfulRunsPerDay };
        if (overrides.Notification.SyncEnabled)
            result = result with { NotifyEnabled = overrides.Notification.NotifyEnabled,
                NotificationTaskIds = overrides.Notification.NotificationTaskIds };
        if (overrides.Advanced.SyncEnabled)
            result = result with { PreHook = overrides.Advanced.PreHook, PostHook = overrides.Advanced.PostHook,
                PreOnceAfterSuccess = overrides.Advanced.PreOnceAfterSuccess, PostFinalOnly = overrides.Advanced.PostFinalOnly };
        return result;
    }

    public static bool ValidRunDays(int value) => value is >= -1 and <= 36500;
    public static bool ValidDailyLimit(int value) => value == -1 || value is >= 1 and <= 9999;
}

public sealed record BindingScriptSource(string CandidateId, Guid RootId, AutomationPath Executable,
    ImmutableArray<string> Arguments, ImmutableArray<AutomationPath> ConfigurationPaths, ImmutableArray<AutomationPath> LogPaths)
{
    public ImmutableArray<AutomationAdapterResource> AdapterResources { get; init; } = [];

    public static AutomationScript Resolve(AutomationScript script, AutomationBinding binding)
    {
        if (binding.Source is not { } source) return script;
        var declarations = source.AdapterResources.IsEmpty ? script.AdapterResources : source.AdapterResources;
        if (binding.ScriptId != script.Id || script.Kind != AutomationKind.Specialized || source.RootId != script.RootId ||
            source.ConfigurationPaths.Length != declarations.Length ||
            source.ConfigurationPaths.Concat(source.LogPaths).Append(source.Executable).Any(path =>
                path.RootId != script.RootId || !AutomationCatalogPolicy.RelativePath(path.RelativePath)))
            throw new AutomationDefinitionException("automation_binding_source_invalid");
        var resolved = script with { Executable = source.Executable, Arguments = source.Arguments,
            ConfigurationPaths = source.ConfigurationPaths, LogPaths = source.LogPaths, AdapterResources = declarations };
        AutomationAdapterPolicy.Validate(resolved);
        return resolved;
    }
}
