using System.Text.Json;
using System.Text.Json.Serialization;
using NexusPipeline.Extensibility.Protocol;

namespace NexusPipeline.Platform.Serialization.Protocol;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WriterJobClosure
{
    [JsonPropertyName("format")]
    public required string Format { get; init; }
    [JsonPropertyName("version")]
    public required long Version { get; init; }
    [JsonPropertyName("instanceId")]
    public required string InstanceId { get; init; }
    [JsonPropertyName("operationId")]
    public required string OperationId { get; init; }
    [JsonPropertyName("writerId")]
    public required string WriterId { get; init; }
    [JsonPropertyName("jobName")]
    public required string JobName { get; init; }
    [JsonPropertyName("sessionId")]
    public required long SessionId { get; init; }
    [JsonPropertyName("journalIds")]
    public required IReadOnlyList<string> JournalIds { get; init; }
    [JsonPropertyName("creator")]
    public required WriterJobClosureProcess Creator { get; init; }
    [JsonPropertyName("root")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WriterJobClosureProcess? Root { get; init; }
    [JsonPropertyName("family")]
    public required IReadOnlyList<WriterJobClosureProcess> Family { get; init; }
    [JsonPropertyName("totalProcesses")]
    public required long TotalProcesses { get; init; }
    [JsonPropertyName("activeProcesses")]
    public required long ActiveProcesses { get; init; }
    [JsonPropertyName("disposition")]
    public required string Disposition { get; init; }
    [JsonPropertyName("runElapsedMilliseconds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RunElapsedMilliseconds { get; init; }
    [JsonPropertyName("closedAt")]
    public required string ClosedAt { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record WriterJobClosureProcess
{
    [JsonPropertyName("processId")]
    public required long ProcessId { get; init; }
    [JsonPropertyName("createdAtUtc")]
    public required string CreatedAtUtc { get; init; }
    [JsonPropertyName("imagePath")]
    public required string ImagePath { get; init; }
    [JsonPropertyName("imageSha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ImageSha256 { get; init; }
    [JsonPropertyName("userSid")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? UserSid { get; init; }
    [JsonPropertyName("elevated")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Elevated { get; init; }
}
