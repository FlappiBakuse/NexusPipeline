using System.Text.Json;
using System.Text.Json.Serialization;
using NexusPipeline.Extensibility.Protocol;

namespace NexusPipeline.Platform.Serialization.Protocol;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EmulatorTargetCommand
{
    [JsonPropertyName("arguments")]
    public required IReadOnlyList<string> Arguments { get; init; }
    [JsonPropertyName("detached")]
    public required bool Detached { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EmulatorTargetFrozen
{
    [JsonPropertyName("selection")]
    public required EmulatorTargetSelection Selection { get; init; }
    [JsonPropertyName("extensionId")]
    public required string ExtensionId { get; init; }
    [JsonPropertyName("providerId")]
    public required string ProviderId { get; init; }
    [JsonPropertyName("installedRevision")]
    public required long InstalledRevision { get; init; }
    [JsonPropertyName("packageSha256")]
    public required string PackageSha256 { get; init; }
    [JsonPropertyName("activationId")]
    public required string ActivationId { get; init; }
    [JsonPropertyName("installationId")]
    public required string InstallationId { get; init; }
    [JsonPropertyName("instanceDirectory")]
    public required string InstanceDirectory { get; init; }
    [JsonPropertyName("instancePhysicalId")]
    public required ExecutionValuesPhysicalIdentity InstancePhysicalId { get; init; }
    [JsonPropertyName("control")]
    public required ExecutionValuesInterpreterImage Control { get; init; }
    [JsonPropertyName("launch")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EmulatorTargetCommand? Launch { get; init; }
    [JsonPropertyName("quit")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EmulatorTargetCommand? Quit { get; init; }
    [JsonPropertyName("adbServerPort")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? AdbServerPort { get; init; }
    [JsonPropertyName("sourceEvidence")]
    public required ExecutionValuesPlanReference SourceEvidence { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EmulatorTargetSelection
{
    [JsonPropertyName("vendor")]
    public required string Vendor { get; init; }
    [JsonPropertyName("emulatorInstanceId")]
    public required string EmulatorInstanceId { get; init; }
    [JsonPropertyName("targetId")]
    public required string TargetId { get; init; }
    [JsonPropertyName("generation")]
    public required string Generation { get; init; }
    [JsonPropertyName("extensionId")]
    public required string ExtensionId { get; init; }
    [JsonPropertyName("providerId")]
    public required string ProviderId { get; init; }
}
