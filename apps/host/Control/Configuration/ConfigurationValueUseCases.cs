using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Control;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Configuration;

namespace NexusPipeline.Host.Control.Configuration;

[SupportedOSPlatform("windows")]
internal sealed class ConfigurationValueUseCases(ConfigurationValueService values)
{
    internal object Read(AuthenticatedControlRequest request, Guid bindingId)
    { request.Require(ControlCapability.ConfigurationRead); return new { bindingId, resources = values.Read(bindingId) }; }
    internal object Files(AuthenticatedControlRequest request, Guid bindingId, string resourceId, long revision, int afterPosition, int limit)
    {
        request.Require(ControlCapability.ConfigurationRead);
        return values.ReadFiles(bindingId, resourceId, revision, afterPosition, limit);
    }
    internal Stream OpenOriginal(AuthenticatedControlRequest request, Guid bindingId, string resourceId, long revision,
        string relativePath, string sourceSha256)
    {
        request.Require(ControlCapability.ConfigurationRead);
        return values.OpenOriginal(bindingId, resourceId, revision, relativePath, sourceSha256);
    }
    internal object Document(AuthenticatedControlRequest request, Guid bindingId, string resourceId, long revision,
        string relativePath, string sourceSha256, string syntax)
    {
        request.Require(ControlCapability.ConfigurationRead);
        return values.ReadDocument(bindingId, resourceId, revision, relativePath, sourceSha256, ParseSyntax(syntax));
    }
    internal object Execute(AuthenticatedControlRequest request, Guid bindingId, string action, JsonElement body)
    {
        request.Require(ControlCapability.ConfigurationEdit);
        var syntax = ParseSyntax(body.GetProperty("syntax").GetString());
        // The request schema validates the embedded config-patch contract by reference.
        var patch = ConfigurationPatchReader.DecodeValidated(body.GetProperty("patch"));
        var revision = body.GetProperty("expectedBindingRevision").GetInt64();
        var path = body.GetProperty("relativePath").GetString()!;
        if (action == "preview") return values.Preview(request.SubjectId, bindingId, revision, path, syntax, patch);
        if (action != "apply") throw new ControlRequestException(404, "control_not_found");
        var result = values.Apply(request.SubjectId, bindingId, revision, path, syntax, patch, DateTimeOffset.UtcNow);
        return new { result.OperationId, bindingId, result.Saved.Address.ResourceId, result.Saved.Revision, result.IsNew, result.HasChanges };
    }

    private static ConfigurationSyntax ParseSyntax(string? syntax) => syntax switch
    {
        "json" => ConfigurationSyntax.Json, "jsonWithComments" => ConfigurationSyntax.JsonWithComments,
        "yaml" => ConfigurationSyntax.Yaml, "ini" => ConfigurationSyntax.Ini,
        _ => throw new ControlRequestException(400, "configuration_value_request_invalid")
    };
}
