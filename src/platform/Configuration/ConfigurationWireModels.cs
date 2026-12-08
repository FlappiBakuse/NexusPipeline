using System.Text.Json;
using System.Text.Json.Serialization;
using NexusPipeline.Extensibility.Protocol;

namespace NexusPipeline.Platform.Serialization.Protocol;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationEditOutput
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
    [JsonPropertyName("sourcePlanDigest")]
    public required string SourcePlanDigest { get; init; }
    [JsonPropertyName("workIdentity")]
    public required ExecutionValuesPhysicalIdentity WorkIdentity { get; init; }
    [JsonPropertyName("output")]
    public required FileTree Output { get; init; }
    [JsonPropertyName("objects")]
    public required IReadOnlyList<FileTreePhysicalObject> Objects { get; init; }
    [JsonPropertyName("writerStop")]
    public required ConfigurationEditOutputWriterStop WriterStop { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationEditOutputWriterStop
{
    [JsonPropertyName("path")]
    public required string Path { get; init; }
    [JsonPropertyName("sizeBytes")]
    public required long SizeBytes { get; init; }
    [JsonPropertyName("sha256")]
    public required string Sha256 { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationEditOutputReference
{
    [JsonPropertyName("format")]
    public required string Format { get; init; }
    [JsonPropertyName("version")]
    public required long Version { get; init; }
    [JsonPropertyName("path")]
    public required string Path { get; init; }
    [JsonPropertyName("sizeBytes")]
    public required long SizeBytes { get; init; }
    [JsonPropertyName("sha256")]
    public required string Sha256 { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationExchangePlan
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
    [JsonPropertyName("operationKind")]
    public required string OperationKind { get; init; }
    [JsonPropertyName("targetPath")]
    public required string TargetPath { get; init; }
    [JsonPropertyName("parentIdentity")]
    public required ExecutionValuesPhysicalIdentity ParentIdentity { get; init; }
    [JsonPropertyName("before")]
    public required FileTree Before { get; init; }
    [JsonPropertyName("candidate")]
    public required FileTree Candidate { get; init; }
    [JsonPropertyName("runState")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionValuesPlanReference? RunState { get; init; }
    [JsonPropertyName("editor")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ConfigurationExchangePlanEditor? Editor { get; init; }
    [JsonPropertyName("physicalClaims")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ConfigurationExchangePlanPhysicalClaimsItem>? PhysicalClaims { get; init; }
    [JsonPropertyName("editPolicy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ConfigurationExchangePlanEditPolicy? EditPolicy { get; init; }
    [JsonPropertyName("originalObjects")]
    public required IReadOnlyList<ConfigurationExchangePlanOriginalObjectsItem> OriginalObjects { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationExchangePlanEditPolicy
{
    [JsonPropertyName("adapter")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ConfigurationExchangePlanEditPolicyAdapter? Adapter { get; init; }
    [JsonPropertyName("writableRoots")]
    public required IReadOnlyList<string> WritableRoots { get; init; }
    [JsonPropertyName("documents")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ConfigurationExchangePlanEditPolicyDocumentsItem>? Documents { get; init; }
    [JsonPropertyName("resultShapes")]
    public required IReadOnlyList<string> ResultShapes { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationExchangePlanEditPolicyAdapter
{
    [JsonPropertyName("extensionId")]
    public required string ExtensionId { get; init; }
    [JsonPropertyName("manifestSha256")]
    public required string ManifestSha256 { get; init; }
    [JsonPropertyName("scriptSha256")]
    public required string ScriptSha256 { get; init; }
    [JsonPropertyName("resourceId")]
    public required string ResourceId { get; init; }
    [JsonPropertyName("relativePath")]
    public required string RelativePath { get; init; }
    [JsonPropertyName("field")]
    public required string Field { get; init; }
    [JsonPropertyName("prepareValue")]
    public required string PrepareValue { get; init; }
    [JsonPropertyName("commitValue")]
    public required string CommitValue { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationExchangePlanEditPolicyDocumentsItem
{
    [JsonPropertyName("relativePath")]
    public required string RelativePath { get; init; }
    [JsonPropertyName("syntax")]
    public required string Syntax { get; init; }
    [JsonPropertyName("required")]
    public required bool Required { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationExchangePlanEditor
{
    [JsonPropertyName("exclusiveProgram")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ExclusiveProgram { get; init; }
    [JsonPropertyName("exclusiveProgramInUserSession")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ExclusiveProgramInUserSession { get; init; }
    [JsonPropertyName("executablePath")]
    public required string ExecutablePath { get; init; }
    [JsonPropertyName("executableSha256")]
    public required string ExecutableSha256 { get; init; }
    [JsonPropertyName("arguments")]
    public required IReadOnlyList<string> Arguments { get; init; }
    [JsonPropertyName("workingDirectory")]
    public required string WorkingDirectory { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationExchangePlanOriginalObjectsItem
{
    [JsonPropertyName("relativePath")]
    public required string RelativePath { get; init; }
    [JsonPropertyName("identity")]
    public required ExecutionValuesPhysicalIdentity Identity { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationExchangePlanPhysicalClaimsItem
{
    [JsonPropertyName("resourceKey")]
    public required string ResourceKey { get; init; }
    [JsonPropertyName("mode")]
    public required string Mode { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationRunState
{
    [JsonPropertyName("format")]
    public required string Format { get; init; }
    [JsonPropertyName("version")]
    public required long Version { get; init; }
    [JsonPropertyName("instanceId")]
    public required string InstanceId { get; init; }
    [JsonPropertyName("ownerOperationId")]
    public required string OwnerOperationId { get; init; }
    [JsonPropertyName("configurationOperationId")]
    public required string ConfigurationOperationId { get; init; }
    [JsonPropertyName("autoSyncEnabled")]
    public required bool AutoSyncEnabled { get; init; }
    [JsonPropertyName("syncInitially")]
    public required bool SyncInitially { get; init; }
    [JsonPropertyName("syncAtFinish")]
    public required bool SyncAtFinish { get; init; }
    [JsonPropertyName("initialPublicationRevision")]
    public required long InitialPublicationRevision { get; init; }
    [JsonPropertyName("inputSnapshot")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExecutionValuesPlanReference? InputSnapshot { get; init; }
    [JsonPropertyName("source")]
    public required ConfigurationRunStateSource Source { get; init; }
    [JsonPropertyName("tasks")]
    public required IReadOnlyList<ConfigurationRunStateTasksItem> Tasks { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationRunStateSource
{
    [JsonPropertyName("bindingId")]
    public required string BindingId { get; init; }
    [JsonPropertyName("resourceId")]
    public required string ResourceId { get; init; }
    [JsonPropertyName("revision")]
    public required long Revision { get; init; }
    [JsonPropertyName("bindingRevision")]
    public required long BindingRevision { get; init; }
    [JsonPropertyName("userId")]
    public required string UserId { get; init; }
    [JsonPropertyName("scriptId")]
    public required string ScriptId { get; init; }
    [JsonPropertyName("snapshot")]
    public required ExecutionValuesPlanReference Snapshot { get; init; }
    [JsonPropertyName("contract")]
    public required ConfigurationRunStateSourceContract Contract { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationRunStateSourceContract
{
    [JsonPropertyName("revision")]
    public required long Revision { get; init; }
    [JsonPropertyName("definitionSha256")]
    public required string DefinitionSha256 { get; init; }
    [JsonPropertyName("instanceKey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? InstanceKey { get; init; }
    [JsonPropertyName("requiresInstance")]
    public required bool RequiresInstance { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationRunStateTasksItem
{
    [JsonPropertyName("relativePath")]
    public required string RelativePath { get; init; }
    [JsonPropertyName("syntax")]
    public required string Syntax { get; init; }
    [JsonPropertyName("access")]
    public required ConfigurationSelectorAccess Access { get; init; }
    [JsonPropertyName("declaration")]
    public required ConfigurationRunStateTasksItemDeclaration Declaration { get; init; }
    [JsonPropertyName("selectedIds")]
    public required IReadOnlyList<string> SelectedIds { get; init; }
    [JsonPropertyName("repetitions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ConfigurationRunStateTasksItemRepetitionsItem>? Repetitions { get; init; }
    [JsonPropertyName("initialValues")]
    public required IReadOnlyList<ConfigurationRunStateTasksItemInitialValuesItem> InitialValues { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationRunStateTasksItemDeclaration
{
    [JsonPropertyName("source")]
    public required JsonElement Source { get; init; }
    [JsonPropertyName("authorizedIds")]
    public required IReadOnlyList<string> AuthorizedIds { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationRunStateTasksItemInitialValuesItem
{
    [JsonPropertyName("taskId")]
    public required string TaskId { get; init; }
    [JsonPropertyName("enabled")]
    public required bool Enabled { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationRunStateTasksItemRepetitionsItem
{
    [JsonPropertyName("taskId")]
    public required string TaskId { get; init; }
    [JsonPropertyName("selector")]
    public required IReadOnlyList<JsonElement> Selector { get; init; }
    [JsonPropertyName("originalCount")]
    public required long OriginalCount { get; init; }
    [JsonPropertyName("invocationCount")]
    public required long InvocationCount { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationWorkspace
{
    [JsonPropertyName("format")]
    public required string Format { get; init; }
    [JsonPropertyName("version")]
    public required long Version { get; init; }
    [JsonPropertyName("instanceId")]
    public required string InstanceId { get; init; }
    [JsonPropertyName("journalId")]
    public required string JournalId { get; init; }
    [JsonPropertyName("planDigest")]
    public required string PlanDigest { get; init; }
    [JsonPropertyName("workPath")]
    public required string WorkPath { get; init; }
    [JsonPropertyName("workIdentity")]
    public required ExecutionValuesPhysicalIdentity WorkIdentity { get; init; }
    [JsonPropertyName("candidateObjects")]
    public required IReadOnlyList<ConfigurationWorkspaceCandidateObjectsItem> CandidateObjects { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ConfigurationWorkspaceCandidateObjectsItem
{
    [JsonPropertyName("relativePath")]
    public required string RelativePath { get; init; }
    [JsonPropertyName("identity")]
    public required ExecutionValuesPhysicalIdentity Identity { get; init; }
}
