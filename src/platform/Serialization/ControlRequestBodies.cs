using System.Text.Json;
using NexusPipeline.Extensibility.Protocol;

namespace NexusPipeline.Platform.Serialization.Protocol;

public sealed record ControlAdapterCommand(
    string Format, long Version, string Action, ControlAdapterCommandSelection Selection,
    long? CandidateIndex = null, string? ProposalDigest = null);

public sealed record ControlAdapterCommandSelection(
    string OperationId, string BindingId, long ExpectedBindingRevision, string ExtensionId,
    long ExpectedInstalledRevision, IReadOnlyList<ControlAdapterCommandSelectionResourcesItem> Resources,
    IReadOnlyList<ConfigPatch>? ConfigurationIntents = null);

public sealed record ControlAdapterCommandSelectionResourcesItem(
    string ResourceId, long ExpectedRevision, string RelativePath);

public sealed record ControlAutomationChange(
    string Format, long Version, string OperationId, long ExpectedCatalogRevision,
    IReadOnlyList<ControlAutomationChangeRootsItem> Roots, IReadOnlyList<ControlAutomationChangeScriptsItem> Scripts,
    IReadOnlyList<ControlAutomationChangeUsersItem> Users,
    IReadOnlyList<ControlAutomationChangeBindingsItem> Bindings,
    IReadOnlyList<ControlAutomationChangeQueuesItem> Queues,
    IReadOnlyList<ControlAutomationChangeSchedulesItem> Schedules,
    IReadOnlyList<ControlAutomationChangeRemovedItem> Removed,
    IReadOnlyList<ControlAutomationChangeEmulatorGroupsItem>? EmulatorGroups = null,
    IReadOnlyList<ControlAutomationChangeEmulatorInstancesItem>? EmulatorInstances = null,
    IReadOnlyList<EmulatorCatalogCandidate>? MergeEmulators = null, bool? RestoreRemovedEmulators = null);

public sealed record ControlAutomationChangeBindingsItem(
    long ExpectedRevision, AutomationRelationsBinding Value);

public sealed record ControlAutomationChangeEmulatorGroupsItem(
    long ExpectedRevision, EmulatorCatalogGroup Value);

public sealed record ControlAutomationChangeEmulatorInstancesItem(
    long ExpectedRevision, EmulatorCatalogInstance Value);

public sealed record ControlAutomationChangeQueuesItem(
    long ExpectedRevision, AutomationRelationsQueue Value);

public sealed record ControlAutomationChangeRemovedItem(
    string Kind, string Id, long ExpectedRevision);

public sealed record ControlAutomationChangeRootsItem(
    string Id, long ExpectedRevision, string Name, string Kind, string Path);

public sealed record ControlAutomationChangeSchedulesItem(
    long ExpectedRevision, AutomationRelationsSchedule Value);

public sealed record ControlAutomationChangeScriptsItem(
    long ExpectedRevision, AutomationScriptScript Value);

public sealed record ControlAutomationChangeUsersItem(
    long ExpectedRevision, AutomationRelationsUser Value);

public sealed record ControlAutomationReorder(
    string Format, long Version, string OperationId, long ExpectedCatalogRevision, string Kind,
    IReadOnlyList<string> Ids, string? GroupId = null);

public sealed record ControlConfigurationImport(
    string Format, long Version, string OperationId, string BindingId, long ExpectedBindingRevision,
    long ExpectedScriptRevision, IReadOnlyList<ControlConfigurationImportResourcesItem> Resources,
    string? CandidateId = null, long? ExpectedInstalledRevision = null);

public sealed record ControlConfigurationImportResourcesItem(
    string ResourceId, long ExpectedRevision);

public sealed record ControlConfigurationValue(
    string Format, long Version, long ExpectedBindingRevision, string RelativePath, string Syntax, ConfigPatch Patch);

public sealed record ControlEmulatorDiscover(
    string Format, long Version, long? ExpectedCatalogRevision = null, IReadOnlyList<string>? RootIds = null);

public sealed record ControlExecutionCancellation(
    string Format, long Version, string RunId, string AttemptId);

public sealed record ControlExtensionApply(
    string Format, long Version, string OperationId, ControlExtensionApplyCommand Command);

public sealed record ControlExtensionApplyCommand(
    string Action, string ExtensionId, long ExpectedInstalledRevision, long ExpectedSettingsRevision,
    JsonElement Catalog, JsonElement Candidate);

public sealed record ControlExtensionReconcile(
    string ExtensionId, long ExpectedInstalledRevision, long ExpectedSettingsRevision);

public sealed record ControlHostSettings(
    string Format, long Version, string OperationId, long ExpectedRevision, ControlHostSettingsValues Values);

public sealed record ControlHostSettingsValues(
    bool AutoStart, ControlHostSettingsValuesDesktop Desktop, ControlHostSettingsValuesService Service,
    long HistoryRetentionDays, string LogLevel, string Locale, ControlHostSettingsValuesProxy Proxy,
    ControlHostSettingsValuesUpdates Updates, IReadOnlyList<ControlHostSettingsValuesExtensionsItem> Extensions,
    ControlHostSettingsValuesAutomaticRetry AutomaticRetry);

public sealed record ControlHostSettingsValuesAutomaticRetry(
    bool Enabled, long BackoffSeconds);

public sealed record ControlHostSettingsValuesDesktop(
    string Mode, bool MinimizeToTray, bool OpenOnStartup);

public sealed record ControlHostSettingsValuesExtensionsItem(
    string ExtensionId, bool Enabled);

public sealed record ControlHostSettingsValuesProxy(
    string Mode, string? Url, string UserName);

public sealed record ControlHostSettingsValuesService(
    long WebPort, bool AllowRemoteAccess, bool McpEnabled, bool McpWriteEnabled, long McpPort);

public sealed record ControlHostSettingsValuesUpdates(
    bool CheckEnabled, bool AutoApplyEnabled, bool PluginAutoUpdateEnabled, string Channel, string? SourceUrl,
    string PluginSource);

public sealed record ControlInterfaceChange(
    string Format, long Version, string OperationId, long ExpectedRevision, ControlInterfaceChangeValues Values);

public sealed record ControlInterfaceChangeValues(
    string Theme, IReadOnlyList<string> DashboardCards, IReadOnlyList<string> PinnedSettings,
    IReadOnlyList<string> CollapsedSettings, string Locale, IReadOnlyList<string>? DashboardAvailableCards = null,
    IReadOnlyDictionary<string, string>? DashboardSizes = null);

public sealed record ControlMaintenancePrepare(
    string Format, long Version, string OperationId, ControlMaintenancePrepareFeed Feed, string HostVersion,
    string Timing, ControlMaintenancePrepareWindow Window);

public sealed record ControlMaintenancePrepareFeed(
    string Channel, long Sequence, string Sha256);

public sealed record ControlMaintenancePrepareWindow(
    string Mode, bool Visible, string Route);

public sealed record ControlNativeEditor(
    string Format, long Version, string SessionId, string BindingId, long ExpectedBindingRevision,
    long ExpectedScriptRevision, string EditorRootId, long ExpectedEditorRootRevision, string EditorRelativePath,
    IReadOnlyList<string> Arguments, IReadOnlyList<ControlNativeEditorResourcesItem> Resources);

public sealed record ControlNativeEditorResourcesItem(
    string ResourceId, long ExpectedRevision);

public sealed record ControlNotificationCommandConfiguration(
    bool ScreenshotEnabled, long TimeoutSeconds, string WebhookKind, string WebhookTemplate, string FeishuAppId,
    string SlackChannelId, string SmtpHost, long SmtpPort, string SmtpSecurity, string SmtpUser, string SmtpFrom,
    string SmtpTo, string SmtpSubjectPrefix);

public sealed record ControlNotificationCommandInput(
    string Name, string Remark, string Kind, bool IsEnabled, ControlNotificationCommandConfiguration Configuration);

public sealed record ControlProjectSurface(
    ControlProjectSurfaceContext Context, IReadOnlyDictionary<string, JsonElement> Input,
    ControlProjectSurfaceDraftBinding? DraftBinding = null, string? OperationId = null);

public sealed record ControlProjectSurfaceContext(
    string SurfaceId, string InstanceId, string EntityId);

public sealed record ControlProjectSurfaceDraftBinding(
    string UserId, string ScriptId, long ScriptRevision, string? CandidateId = null);

public sealed record ControlScriptSource(
    string Format, long Version, string OperationId, string ExtensionId, long ExpectedInstalledRevision,
    string RootPath, string? Purpose = null);

public sealed record ControlServiceSettings(
    string Format, long Version, string OperationId, long ExpectedRevision, ControlServiceSettingsService Service);

public sealed record ControlServiceSettingsService(
    long WebPort, bool AllowRemoteAccess, bool McpEnabled, bool McpWriteEnabled, long McpPort);

public sealed record DesktopChannel(
    string Format, long Version, string InstanceId, string ClientId, string CorrelationId, string SessionId,
    string Type, bool? IsVisible = null, string? Url = null, bool? IsApproved = null, string? PermitId = null,
    string? ExpiresAt = null, string? Code = null);
