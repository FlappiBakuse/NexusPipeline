using System.Text.Json;
using System.Text.Json.Serialization;
using NexusPipeline.Extensibility.Protocol;

namespace NexusPipeline.Platform.Serialization.Protocol;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionAdapter
{
    [JsonPropertyName("installedRevision")]
    public required long InstalledRevision { get; init; }
    [JsonPropertyName("installedJournalId")]
    public required string InstalledJournalId { get; init; }
    [JsonPropertyName("installedFootprint")]
    public required ExecutionValuesPlanReference InstalledFootprint { get; init; }
    [JsonPropertyName("manifest")]
    public required ExecutionPlanContentReference Manifest { get; init; }
    [JsonPropertyName("script")]
    public required ExecutionPlanContentReference Script { get; init; }
    [JsonPropertyName("compiled")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionValuesPlanReference? Compiled { get; init; }
    [JsonPropertyName("compiledProvider")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CompiledProvider { get; init; }
    [JsonPropertyName("compiledResources")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? CompiledResources { get; init; }
    [JsonPropertyName("sourceFiles")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ExecutionAdapterSourceFile>? SourceFiles { get; init; }
    [JsonPropertyName("resources")]
    public required IReadOnlyList<ExecutionAdapterResource> Resources { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionAdapterResource
{
    [JsonPropertyName("resourceId")]
    public required string ResourceId { get; init; }
    [JsonPropertyName("relativePath")]
    public required string RelativePath { get; init; }
    [JsonPropertyName("revision")]
    public required long Revision { get; init; }
    [JsonPropertyName("sha256")]
    public required string Sha256 { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionAdapterSourceFile
{
    [JsonPropertyName("relativePath")]
    public required string RelativePath { get; init; }
    [JsonPropertyName("path")]
    public required string Path { get; init; }
    [JsonPropertyName("content")]
    public required ExecutionAdapterSourceFileContent Content { get; init; }
    [JsonPropertyName("identity")]
    public required ExecutionValuesPhysicalIdentity Identity { get; init; }
    [JsonPropertyName("parentIdentity")]
    public required ExecutionValuesPhysicalIdentity ParentIdentity { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionAdapterSourceFileContent
{
    [JsonPropertyName("relativePath")]
    public required string RelativePath { get; init; }
    [JsonPropertyName("sizeBytes")]
    public required long SizeBytes { get; init; }
    [JsonPropertyName("sha256")]
    public required string Sha256 { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionJournal
{
    [JsonPropertyName("format")]
    public required string Format { get; init; }
    [JsonPropertyName("version")]
    public required long Version { get; init; }
    [JsonPropertyName("instanceId")]
    public required string InstanceId { get; init; }
    [JsonPropertyName("journalId")]
    public required string JournalId { get; init; }
    [JsonPropertyName("operationId")]
    public required string OperationId { get; init; }
    [JsonPropertyName("runId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RunId { get; init; }
    [JsonPropertyName("attemptId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AttemptId { get; init; }
    [JsonPropertyName("operationKind")]
    public required string OperationKind { get; init; }
    [JsonPropertyName("phase")]
    public required string Phase { get; init; }
    [JsonPropertyName("revision")]
    public required long Revision { get; init; }
    [JsonPropertyName("updatedAt")]
    public required string UpdatedAt { get; init; }
    [JsonPropertyName("planDigest")]
    public required string PlanDigest { get; init; }
    [JsonPropertyName("planPath")]
    public required string PlanPath { get; init; }
    [JsonPropertyName("resourceKeys")]
    public required IReadOnlyList<string> ResourceKeys { get; init; }
    [JsonPropertyName("participants")]
    public required IReadOnlyList<ExecutionJournalParticipantsItem> Participants { get; init; }
    [JsonPropertyName("receipts")]
    public required IReadOnlyList<ExecutionJournalReceiptsItem> Receipts { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionJournalParticipantsItem
{
    [JsonPropertyName("participantId")]
    public required string ParticipantId { get; init; }
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }
    [JsonPropertyName("resourceKey")]
    public required string ResourceKey { get; init; }
    [JsonPropertyName("identity")]
    public required IReadOnlyDictionary<string, JsonElement> Identity { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionJournalReceiptsItem
{
    [JsonPropertyName("receiptId")]
    public required string ReceiptId { get; init; }
    [JsonPropertyName("recordedAt")]
    public required string RecordedAt { get; init; }
    [JsonPropertyName("stepId")]
    public required string StepId { get; init; }
    [JsonPropertyName("effect")]
    public required string Effect { get; init; }
    [JsonPropertyName("detailCode")]
    public required string DetailCode { get; init; }
    [JsonPropertyName("outcomes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionOutcomes? Outcomes { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionOutcomes
{
    [JsonPropertyName("engineOutcome")]
    public required string EngineOutcome { get; init; }
    [JsonPropertyName("businessOutcome")]
    public required string BusinessOutcome { get; init; }
    [JsonPropertyName("lifecycleOutcome")]
    public required string LifecycleOutcome { get; init; }
    [JsonPropertyName("recoveryOutcome")]
    public required string RecoveryOutcome { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionPlan
{
    [JsonPropertyName("format")]
    public required string Format { get; init; }
    [JsonPropertyName("version")]
    public required long Version { get; init; }
    [JsonPropertyName("instanceId")]
    public required string InstanceId { get; init; }
    [JsonPropertyName("runId")]
    public required string RunId { get; init; }
    [JsonPropertyName("queueId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? QueueId { get; init; }
    [JsonPropertyName("createdAt")]
    public required string CreatedAt { get; init; }
    [JsonPropertyName("definitionBundle")]
    public required ExecutionPlanContentReference DefinitionBundle { get; init; }
    [JsonPropertyName("settingsRevision")]
    public required long SettingsRevision { get; init; }
    [JsonPropertyName("judgementNetwork")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionPlanJudgementNetwork? JudgementNetwork { get; init; }
    [JsonPropertyName("captureRuntime")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionPlanCaptureRuntime? CaptureRuntime { get; init; }
    [JsonPropertyName("selection")]
    public required IReadOnlyList<ExecutionPlanSelectionItem> Selection { get; init; }
    [JsonPropertyName("configurationSlots")]
    public required IReadOnlyList<ExecutionPlanConfigurationSlotsItem> ConfigurationSlots { get; init; }
    [JsonPropertyName("sourceRevisions")]
    public required IReadOnlyList<ExecutionPlanSourceRevisionsItem> SourceRevisions { get; init; }
    [JsonPropertyName("rootBindings")]
    public required IReadOnlyList<ExecutionPlanRootBindingsItem> RootBindings { get; init; }
    [JsonPropertyName("steps")]
    public required IReadOnlyList<ExecutionPlanStep> Steps { get; init; }
    [JsonPropertyName("physicalClaims")]
    public required IReadOnlyList<ExecutionPlanPhysicalClaimsItem> PhysicalClaims { get; init; }
    [JsonPropertyName("resourceKeys")]
    public required IReadOnlyList<string> ResourceKeys { get; init; }
    [JsonPropertyName("completionAction")]
    public required string CompletionAction { get; init; }
    [JsonPropertyName("budget")]
    public required ExecutionPlanBudget Budget { get; init; }
    [JsonPropertyName("retryPolicy")]
    public required ExecutionPlanRetryPolicy RetryPolicy { get; init; }
    [JsonPropertyName("extensionLocks")]
    public required IReadOnlyList<ExecutionPlanExtensionLocksItem> ExtensionLocks { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionPlanBudget
{
    [JsonPropertyName("totalTimeoutSeconds")]
    public required long TotalTimeoutSeconds { get; init; }
    [JsonPropertyName("stopTimeoutSeconds")]
    public required long StopTimeoutSeconds { get; init; }
    [JsonPropertyName("drainTimeoutSeconds")]
    public required long DrainTimeoutSeconds { get; init; }
    [JsonPropertyName("judgementTimeoutSeconds")]
    public required long JudgementTimeoutSeconds { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionPlanCaptureRuntime
{
    [JsonPropertyName("broker")]
    public required ExecutionValuesInterpreterImage Broker { get; init; }
    [JsonPropertyName("brokerDeployment")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BrokerDeployment { get; init; }
    [JsonPropertyName("timeoutMilliseconds")]
    public required long TimeoutMilliseconds { get; init; }
    [JsonPropertyName("maximumPngBytes")]
    public required long MaximumPngBytes { get; init; }
    [JsonPropertyName("maximumFramesPerStep")]
    public required long MaximumFramesPerStep { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionPlanConfigurationSlotsItem
{
    [JsonPropertyName("stepId")]
    public required string StepId { get; init; }
    [JsonPropertyName("bindingId")]
    public required string BindingId { get; init; }
    [JsonPropertyName("resourceId")]
    public required string ResourceId { get; init; }
    [JsonPropertyName("targetPath")]
    public required string TargetPath { get; init; }
    [JsonPropertyName("expectedRevision")]
    public required long ExpectedRevision { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionPlanContentReference
{
    [JsonPropertyName("relativePath")]
    public required string RelativePath { get; init; }
    [JsonPropertyName("sizeBytes")]
    public required long SizeBytes { get; init; }
    [JsonPropertyName("sha256")]
    public required string Sha256 { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionPlanExtensionLocksItem
{
    [JsonPropertyName("extensionId")]
    public required string ExtensionId { get; init; }
    [JsonPropertyName("packageVersion")]
    public required string PackageVersion { get; init; }
    [JsonPropertyName("sdkVersion")]
    public required string SdkVersion { get; init; }
    [JsonPropertyName("contractFingerprint")]
    public required string ContractFingerprint { get; init; }
    [JsonPropertyName("manifestSha256")]
    public required string ManifestSha256 { get; init; }
    [JsonPropertyName("packageSha256")]
    public required string PackageSha256 { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionPlanHook
{
    [JsonPropertyName("role")]
    public required string Role { get; init; }
    [JsonPropertyName("launchKind")]
    public required string LaunchKind { get; init; }
    [JsonPropertyName("source")]
    public required ExecutionValuesInterpreterImage Source { get; init; }
    [JsonPropertyName("command")]
    public required ExecutionValuesInterpreterImage Command { get; init; }
    [JsonPropertyName("sourceArguments")]
    public required IReadOnlyList<string> SourceArguments { get; init; }
    [JsonPropertyName("arguments")]
    public required IReadOnlyList<string> Arguments { get; init; }
    [JsonPropertyName("workingDirectory")]
    public required string WorkingDirectory { get; init; }
    [JsonPropertyName("workingDirectoryIdentity")]
    public required ExecutionValuesPhysicalIdentity WorkingDirectoryIdentity { get; init; }
    [JsonPropertyName("onceAfterSuccess")]
    public required bool OnceAfterSuccess { get; init; }
    [JsonPropertyName("finalOnly")]
    public required bool FinalOnly { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionPlanJudgementNetwork
{
    [JsonPropertyName("proxyMode")]
    public required string ProxyMode { get; init; }
    [JsonPropertyName("proxyUrl")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProxyUrl { get; init; }
    [JsonPropertyName("proxyUserName")]
    public required string ProxyUserName { get; init; }
    [JsonPropertyName("passwordRevision")]
    public required long PasswordRevision { get; init; }
    [JsonPropertyName("passwordSecretId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PasswordSecretId { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionPlanJudgementWorker
{
    [JsonPropertyName("pythonExecutable")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PythonExecutable { get; init; }
    [JsonPropertyName("scriptSha256")]
    public required string ScriptSha256 { get; init; }
    [JsonPropertyName("maximumInvocations")]
    public required long MaximumInvocations { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionPlanLogTarget
{
    [JsonPropertyName("declarationIndex")]
    public required long DeclarationIndex { get; init; }
    [JsonPropertyName("scopePath")]
    public required string ScopePath { get; init; }
    [JsonPropertyName("selector")]
    public required string Selector { get; init; }
    [JsonPropertyName("timeZoneId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TimeZoneId { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionPlanPhysicalClaimsItem
{
    [JsonPropertyName("resourceKey")]
    public required string ResourceKey { get; init; }
    [JsonPropertyName("mode")]
    public required string Mode { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionPlanRetryPolicy
{
    [JsonPropertyName("safety")]
    public required string Safety { get; init; }
    [JsonPropertyName("hostApproved")]
    public required bool HostApproved { get; init; }
    [JsonPropertyName("maximumAttempts")]
    public required long MaximumAttempts { get; init; }
    [JsonPropertyName("deadlineUtc")]
    public required string DeadlineUtc { get; init; }
    [JsonPropertyName("backoffSeconds")]
    public required long BackoffSeconds { get; init; }
    [JsonPropertyName("idempotencyKey")]
    public required string IdempotencyKey { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionPlanRootBindingsItem
{
    [JsonPropertyName("rootId")]
    public required string RootId { get; init; }
    [JsonPropertyName("path")]
    public required string Path { get; init; }
    [JsonPropertyName("identity")]
    public required ExecutionValuesPhysicalIdentity Identity { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionPlanSelectionItem
{
    [JsonPropertyName("stepId")]
    public required string StepId { get; init; }
    [JsonPropertyName("bindingId")]
    public required string BindingId { get; init; }
    [JsonPropertyName("scriptId")]
    public required string ScriptId { get; init; }
    [JsonPropertyName("userId")]
    public required string UserId { get; init; }
    [JsonPropertyName("disposition")]
    public required string Disposition { get; init; }
    [JsonPropertyName("reasonCode")]
    public required string ReasonCode { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionPlanSourceRevisionsItem
{
    [JsonPropertyName("entityKind")]
    public required string EntityKind { get; init; }
    [JsonPropertyName("entityId")]
    public required string EntityId { get; init; }
    [JsonPropertyName("revision")]
    public required long Revision { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionPlanStep
{
    [JsonPropertyName("stepId")]
    public required string StepId { get; init; }
    [JsonPropertyName("scriptId")]
    public required string ScriptId { get; init; }
    [JsonPropertyName("userId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UserId { get; init; }
    [JsonPropertyName("bindingId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BindingId { get; init; }
    [JsonPropertyName("engineKind")]
    public required string EngineKind { get; init; }
    [JsonPropertyName("purpose")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Purpose { get; init; }
    [JsonPropertyName("exclusiveProgram")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ExclusiveProgram { get; init; }
    [JsonPropertyName("exclusiveProgramInUserSession")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ExclusiveProgramInUserSession { get; init; }
    [JsonPropertyName("judgementWorker")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionPlanJudgementWorker? JudgementWorker { get; init; }
    [JsonPropertyName("provider")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionProvider? Provider { get; init; }
    [JsonPropertyName("adapter")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionAdapter? Adapter { get; init; }
    [JsonPropertyName("target")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionTarget? Target { get; init; }
    [JsonPropertyName("hooks")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ExecutionPlanHook>? Hooks { get; init; }
    [JsonPropertyName("extensionId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ExtensionId { get; init; }
    [JsonPropertyName("entryId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EntryId { get; init; }
    [JsonPropertyName("maximumSuccessfulRunsPerDay")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? MaximumSuccessfulRunsPerDay { get; init; }
    [JsonPropertyName("maximumAttempts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? MaximumAttempts { get; init; }
    [JsonPropertyName("totalTimeoutSeconds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? TotalTimeoutSeconds { get; init; }
    [JsonPropertyName("dependsOn")]
    public required IReadOnlyList<string> DependsOn { get; init; }
    [JsonPropertyName("executablePath")]
    public required string ExecutablePath { get; init; }
    [JsonPropertyName("imageSizeBytes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ImageSizeBytes { get; init; }
    [JsonPropertyName("imageSha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImageSha256 { get; init; }
    [JsonPropertyName("imageIdentity")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionValuesPhysicalIdentity? ImageIdentity { get; init; }
    [JsonPropertyName("parentIdentity")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionValuesPhysicalIdentity? ParentIdentity { get; init; }
    [JsonPropertyName("arguments")]
    public required IReadOnlyList<string> Arguments { get; init; }
    [JsonPropertyName("workingDirectory")]
    public required string WorkingDirectory { get; init; }
    [JsonPropertyName("workingDirectoryIdentity")]
    public required ExecutionValuesPhysicalIdentity WorkingDirectoryIdentity { get; init; }
    [JsonPropertyName("tasks")]
    public required IReadOnlyList<TaskDefinitionsTask> Tasks { get; init; }
    [JsonPropertyName("selectedTaskIds")]
    public required IReadOnlyList<string> SelectedTaskIds { get; init; }
    [JsonPropertyName("updateConfigurationAtFinish")]
    public required bool UpdateConfigurationAtFinish { get; init; }
    [JsonPropertyName("configurationTargets")]
    public required IReadOnlyList<string> ConfigurationTargets { get; init; }
    [JsonPropertyName("logTargets")]
    public required IReadOnlyList<ExecutionPlanLogTarget> LogTargets { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionProvider
{
    [JsonPropertyName("gracefulStop")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? GracefulStop { get; init; }
    [JsonPropertyName("targetControl")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? TargetControl { get; init; }
    [JsonPropertyName("extensionId")]
    public required string ExtensionId { get; init; }
    [JsonPropertyName("entryId")]
    public required string EntryId { get; init; }
    [JsonPropertyName("activationId")]
    public required string ActivationId { get; init; }
    [JsonPropertyName("verification")]
    public required string Verification { get; init; }
    [JsonPropertyName("protocol")]
    public required string Protocol { get; init; }
    [JsonPropertyName("manifest")]
    public required ExecutionValuesPlanReference Manifest { get; init; }
    [JsonPropertyName("packageArchive")]
    public required ExecutionValuesInterpreterImage PackageArchive { get; init; }
    [JsonPropertyName("worker")]
    public required ExecutionValuesInterpreterImage Worker { get; init; }
    [JsonPropertyName("upstream")]
    public required ExecutionValuesInterpreterImage Upstream { get; init; }
    [JsonPropertyName("upstreamArguments")]
    public required IReadOnlyList<string> UpstreamArguments { get; init; }
    [JsonPropertyName("launcher")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionProviderLauncher? Launcher { get; init; }
    [JsonPropertyName("packageRoot")]
    public required string PackageRoot { get; init; }
    [JsonPropertyName("packageRootIdentity")]
    public required ExecutionValuesPhysicalIdentity PackageRootIdentity { get; init; }
    [JsonPropertyName("retry")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionProviderRetry? Retry { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionProviderLauncher
{
    [JsonPropertyName("image")]
    public required ExecutionValuesInterpreterImage Image { get; init; }
    [JsonPropertyName("arguments")]
    public required IReadOnlyList<string> Arguments { get; init; }
    [JsonPropertyName("writesManagedConfiguration")]
    public required bool WritesManagedConfiguration { get; init; }
    [JsonPropertyName("terminalProtocol")]
    public required string TerminalProtocol { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionTarget
{
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }
    [JsonPropertyName("launchByHost")]
    public required bool LaunchByHost { get; init; }
    [JsonPropertyName("waitSeconds")]
    public required long WaitSeconds { get; init; }
    [JsonPropertyName("forceCloseAtEnd")]
    public required bool ForceCloseAtEnd { get; init; }
    [JsonPropertyName("pc")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionTargetPc? Pc { get; init; }
    [JsonPropertyName("android")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionTargetAndroid? Android { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionTargetAndroid
{
    [JsonPropertyName("driver")]
    public required string Driver { get; init; }
    [JsonPropertyName("emulator")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EmulatorTargetFrozen? Emulator { get; init; }
    [JsonPropertyName("tool")]
    public required ExecutionValuesInterpreterImage Tool { get; init; }
    [JsonPropertyName("screenshotTool")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionValuesInterpreterImage? ScreenshotTool { get; init; }
    [JsonPropertyName("endpoint")]
    public required string Endpoint { get; init; }
    [JsonPropertyName("emulatorInstanceId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EmulatorInstanceId { get; init; }
    [JsonPropertyName("package")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Package { get; init; }
    [JsonPropertyName("startArguments")]
    public required IReadOnlyList<string> StartArguments { get; init; }
    [JsonPropertyName("mapping")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionTargetAndroidMapping? Mapping { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionTargetAndroidMapping
{
    [JsonPropertyName("index")]
    public required long Index { get; init; }
    [JsonPropertyName("endpointPort")]
    public required long EndpointPort { get; init; }
    [JsonPropertyName("infoEvidence")]
    public required ExecutionValuesPlanReference InfoEvidence { get; init; }
    [JsonPropertyName("managerImageSha256")]
    public required string ManagerImageSha256 { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionTargetLaunch
{
    [JsonPropertyName("launchKind")]
    public required string LaunchKind { get; init; }
    [JsonPropertyName("sourcePath")]
    public required string SourcePath { get; init; }
    [JsonPropertyName("commandPath")]
    public required string CommandPath { get; init; }
    [JsonPropertyName("sourceArguments")]
    public required IReadOnlyList<string> SourceArguments { get; init; }
    [JsonPropertyName("arguments")]
    public required IReadOnlyList<string> Arguments { get; init; }
    [JsonPropertyName("workingDirectory")]
    public required string WorkingDirectory { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExecutionTargetPc
{
    [JsonPropertyName("launch")]
    public required ExecutionTargetLaunch Launch { get; init; }
    [JsonPropertyName("readyExecutable")]
    public required string ReadyExecutable { get; init; }
    [JsonPropertyName("readinessMode")]
    public required string ReadinessMode { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RunAttemptPlan
{
    [JsonPropertyName("format")]
    public required string Format { get; init; }
    [JsonPropertyName("version")]
    public required long Version { get; init; }
    [JsonPropertyName("instanceId")]
    public required string InstanceId { get; init; }
    [JsonPropertyName("operationId")]
    public required string OperationId { get; init; }
    [JsonPropertyName("journalId")]
    public required string JournalId { get; init; }
    [JsonPropertyName("runId")]
    public required string RunId { get; init; }
    [JsonPropertyName("attemptId")]
    public required string AttemptId { get; init; }
    [JsonPropertyName("attemptOrdinal")]
    public required long AttemptOrdinal { get; init; }
    [JsonPropertyName("executionPlan")]
    public required ExecutionValuesPlanReference ExecutionPlan { get; init; }
    [JsonPropertyName("configurationPlans")]
    public required IReadOnlyList<RunAttemptPlanConfigurationPlansItem> ConfigurationPlans { get; init; }
    [JsonPropertyName("initialLogs")]
    public required IReadOnlyList<RunAttemptPlanInitialLogsItem> InitialLogs { get; init; }
    [JsonPropertyName("outputDirectory")]
    public required string OutputDirectory { get; init; }
    [JsonPropertyName("logDirectory")]
    public required string LogDirectory { get; init; }
    [JsonPropertyName("resourceKeys")]
    public required IReadOnlyList<string> ResourceKeys { get; init; }
    [JsonPropertyName("startRequest")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionValuesPlanReference? StartRequest { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RunAttemptPlanConfigurationPlansItem
{
    [JsonPropertyName("stepId")]
    public required string StepId { get; init; }
    [JsonPropertyName("plan")]
    public required ExecutionValuesPlanReference Plan { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record RunAttemptPlanInitialLogsItem
{
    [JsonPropertyName("path")]
    public required string Path { get; init; }
    [JsonPropertyName("parentIdentity")]
    public required ExecutionValuesPhysicalIdentity ParentIdentity { get; init; }
    [JsonPropertyName("before")]
    public required FileTree Before { get; init; }
    [JsonPropertyName("originalObjects")]
    public required IReadOnlyList<FileTreePhysicalObject> OriginalObjects { get; init; }
}
