using System.Text.Json;
using System.Text.Json.Serialization;
using NexusPipeline.Extensibility.Protocol;

namespace NexusPipeline.Platform.Serialization.Protocol;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FileTree
{
    [JsonPropertyName("shape")]
    public required string Shape { get; init; }
    [JsonPropertyName("entries")]
    public required IReadOnlyList<FileTreeEntriesItem> Entries { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FileTreeEntriesItem
{
    [JsonPropertyName("relativePath")]
    public required string RelativePath { get; init; }
    [JsonPropertyName("kind")]
    public required string Kind { get; init; }
    [JsonPropertyName("sizeBytes")]
    public required long SizeBytes { get; init; }
    [JsonPropertyName("sha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sha256 { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record FileTreePhysicalObject
{
    [JsonPropertyName("relativePath")]
    public required string RelativePath { get; init; }
    [JsonPropertyName("identity")]
    public required ExecutionValuesPhysicalIdentity Identity { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record Instance
{
    [JsonPropertyName("format")]
    public required string Format { get; init; }
    [JsonPropertyName("version")]
    public required long Version { get; init; }
    [JsonPropertyName("dataFormatVersion")]
    public required long DataFormatVersion { get; init; }
    [JsonPropertyName("instanceId")]
    public required string InstanceId { get; init; }
    [JsonPropertyName("createdAt")]
    public required string CreatedAt { get; init; }
    [JsonPropertyName("runtimeRoot")]
    public required string RuntimeRoot { get; init; }
}
