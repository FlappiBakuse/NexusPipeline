using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Serialization.Protocol;

namespace NexusPipeline.Platform.Serialization;

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    GenerationMode = JsonSourceGenerationMode.Metadata, AllowDuplicateProperties = false,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true, MaxDepth = StrictJson.MaximumDepth)]
[JsonSerializable(typeof(ExecutionSelectionBody))]
[JsonSerializable(typeof(ControlExecutionCancellation))]
[JsonSerializable(typeof(ControlEmulatorDiscover))]
[JsonSerializable(typeof(MediaGrantBody))]
[JsonSerializable(typeof(RecordRetirementBody))]
[JsonSerializable(typeof(ControlConfigurationImport))]
[JsonSerializable(typeof(ScriptRootBody))]
[JsonSerializable(typeof(ControlScriptSource))]
[JsonSerializable(typeof(AutomationImportBody))]
[JsonSerializable(typeof(ControlAutomationChange))]
[JsonSerializable(typeof(AutomationDraftChangeBody))]
[JsonSerializable(typeof(ControlAutomationReorder))]
[JsonSerializable(typeof(ControlAdapterCommand))]
[JsonSerializable(typeof(ControlConfigurationValue))]
[JsonSerializable(typeof(ControlExtensionApply))]
[JsonSerializable(typeof(ExtensionCatalogBody))]
[JsonSerializable(typeof(ExtensionCandidateBody))]
[JsonSerializable(typeof(ControlExtensionReconcile))]
[JsonSerializable(typeof(ControlHostSettings))]
[JsonSerializable(typeof(ControlInterfaceChange))]
[JsonSerializable(typeof(ControlServiceSettings))]
[JsonSerializable(typeof(ControlMaintenancePrepare))]
[JsonSerializable(typeof(ControlNativeEditor))]
[JsonSerializable(typeof(NativeEditorFinishBody))]
[JsonSerializable(typeof(ControlNotificationCommandInput))]
[JsonSerializable(typeof(NotificationCommandBody))]
[JsonSerializable(typeof(ProjectCommandBody))]
[JsonSerializable(typeof(ControlProjectSurface))]
[JsonSerializable(typeof(DesktopChannel))]
[JsonSerializable(typeof(DesktopLoginBody))]
[JsonSerializable(typeof(McpInitialization))]
[JsonSerializable(typeof(McpOperationRead))]
internal sealed partial class ControlRequestJson : JsonSerializerContext
{
    internal static T Read<T>(ReadOnlySpan<byte> value, JsonTypeInfo<T> type) where T : class =>
        JsonSerializer.Deserialize(value, type) ?? throw Invalid();

    internal static T Read<T>(JsonElement value, JsonTypeInfo<T> type) where T : class =>
        value.ValueKind == JsonValueKind.Object && value.Deserialize(type) is { } request ? request : throw Invalid();

    internal static JsonException Invalid() => new("unsupported_or_invalid_contract");

    internal static void Require(bool condition)
    {
        if (!condition) throw Invalid();
    }

    internal static void Envelope(string format, long version, string name) =>
        Require(format == "nexus.control." + name && version == 1);

    internal const long MaximumRevision = 9007199254740991;
    internal static bool Revision(long value, long minimum = 0) => value >= minimum && value <= MaximumRevision;

    internal static bool Text(string? value, int minimum, int maximum)
    {
        if (value is null || value.Length < minimum || value.Length > maximum * 2) return false;
        if (value.Length <= maximum && !value.Any(char.IsSurrogate)) return true;
        var count = 0;
        foreach (var _ in value.EnumerateRunes()) count++;
        return count >= minimum && count <= maximum;
    }

    internal static bool Digest(string? value) => value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static bool ExtensionId(string? value) => value is { Length: > 0 and <= 80 } &&
        Regex.IsMatch(value, @"\A[a-z][a-z0-9]*(?:-[a-z0-9]+)*\z", RegexOptions.CultureInvariant);

    internal static bool IsUuid(string? value) => Guid.TryParseExact(value, "D", out _);

    internal static bool CanonicalUuid(string? value, out Guid id) =>
        Guid.TryParseExact(value, "D", out id) && id != Guid.Empty && value == id.ToString("D");
}

internal sealed record ExecutionSelectionBody(string Format, long Version, long ExpectedCatalogRevision,
    long ExpectedSettingsRevision, ExecutionTargetBody Target)
{
    internal ExecutionSelectionRequest Validate()
    {
        ControlRequestJson.Envelope(Format, Version, "execution-selection");
        ControlRequestJson.Require(ExpectedCatalogRevision >= 0 && ExpectedSettingsRevision >= 0);
        return new(Target.Validate(), ExpectedCatalogRevision, ExpectedSettingsRevision);
    }
}

internal sealed record ExecutionTargetBody(string Kind)
{
    public JsonElement BindingId { get; init; }
    public JsonElement ScriptId { get; init; }
    public JsonElement UserId { get; init; }
    public JsonElement QueueId { get; init; }

    internal NexusPipeline.Core.Execution.ExecutionTarget Validate() => Kind switch
    {
        "binding" when Missing(ScriptId, UserId, QueueId) => new BindingTarget(Id(BindingId)),
        "projectInitialization" when Missing(ScriptId, UserId, QueueId) => new ProjectInitializationTarget(Id(BindingId)),
        "script" when Missing(BindingId, UserId, QueueId) => new ScriptTarget(Id(ScriptId)),
        "scriptUser" when Missing(BindingId, QueueId) => new ScriptUserTarget(Id(ScriptId), Id(UserId)),
        "queue" when Missing(BindingId, ScriptId, UserId) => new QueueTarget(Id(QueueId)),
        _ => throw ControlRequestJson.Invalid()
    };

    private static bool Missing(params JsonElement[] values) =>
        values.All(value => value.ValueKind == JsonValueKind.Undefined);
    private static Guid Id(JsonElement value) =>
        value.ValueKind == JsonValueKind.String && ControlRequestJson.CanonicalUuid(value.GetString(), out var id)
            ? id : throw ControlRequestJson.Invalid();
}

internal sealed record McpInitialization(string ProtocolVersion, JsonElement Capabilities, McpClientInfo ClientInfo)
{
    internal void Validate() => ControlRequestJson.Require(ControlRequestJson.Text(ProtocolVersion, 1, 32) &&
        Capabilities.ValueKind == JsonValueKind.Object && ControlRequestJson.Text(ClientInfo.Name, 1, 128) &&
        ControlRequestJson.Text(ClientInfo.Version, 1, 64));
}

internal sealed record McpClientInfo(string Name, string Version)
{
    public JsonElement Title { get; init; }
    public JsonElement WebsiteUrl { get; init; }
    public JsonElement Icons { get; init; }
}

internal sealed record McpOperationRead(string OperationId);

internal sealed record AutomationImportBody(string Format, long Version, string Action, string OperationId,
    long ExpectedRevision, string PreviewDigest, JsonElement Bundle,
    IReadOnlyList<AutomationImportPathBody> Roots, IReadOnlyList<AutomationImportPathBody> Attachments);

internal sealed record AutomationImportPathBody(string Id, string Path);

internal sealed record AutomationDraftChangeBody(ControlAutomationChange Change, IReadOnlyList<string> Candidates);

internal sealed record ExtensionCatalogBody(string Channel, string GenerationId, long Sequence, string Sha256);

internal sealed record ExtensionCandidateBody(string ExtensionId, string ArtifactName, string PackageVersion, string Kind,
    string MinHostVersion, string SdkVersion, string ArtifactUrl, long ArtifactBytes, string ArtifactSha256, string ManifestSha256)
{
    public JsonElement Metadata { get; init; }
}

internal sealed record ProjectCommandBody(string Format, long Version, string Action)
{
    public string? BindingId { get; init; }
    public long? ExpectedBindingRevision { get; init; }
    public string? ScriptId { get; init; }
    public long? ExpectedScriptRevision { get; init; }
    public string? ExtensionId { get; init; }
    public string? OperationId { get; init; }
    public long? ExpectedSelectionRevision { get; init; }
    public JsonElement Selection { get; init; }
    public string? PreviewId { get; init; }
    public string? Asset { get; init; }
    public string? ProviderId { get; init; }
    public bool? Finish { get; init; }

    [JsonIgnore]
    public JsonElement ProtectedInputs { get; init; }
}

internal sealed record MediaGrantBody(string Format, long Version, string RunId, string AttemptId, string ExtensionId, string ProviderId);

internal sealed record RecordRetirementBody(string Format, long Version, string OperationId, string AfterSha256, int Limit);

internal sealed record ScriptRootBody(string Format, long Version, string RootPath);

internal sealed record NativeEditorFinishBody(string Format, long Version, string OperationId, long ExpectedSessionRevision);

internal sealed record NotificationCommandBody(string Format, long Version, string Action, string OperationId, long ExpectedCatalogRevision)
{
    public string? TaskId { get; init; }
    public long? ExpectedTaskRevision { get; init; }
    public ControlNotificationCommandInput? Input { get; init; }
    public IReadOnlyList<string>? Order { get; init; }
    public int? Maximum { get; init; }

    [JsonIgnore]
    public JsonElement Secrets { get; init; }
}

internal sealed record DesktopLoginBody(string Format, long Version, string InstanceId, string NativeClientId,
    string SessionId, string CorrelationId, string Type)
{
    public string? CaptureId { get; init; }
    public string? Nonce { get; init; }
    public string? Status { get; init; }
    public JsonElement Offers { get; init; }
    public bool? Accepted { get; init; }

    [JsonIgnore]
    public JsonElement Values { get; init; }
}
