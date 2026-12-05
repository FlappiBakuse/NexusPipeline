using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Control;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Serialization.Protocol;
using NexusPipeline.Platform.Extensions;

namespace NexusPipeline.Host.Control.Configuration;

[SupportedOSPlatform("windows")]
internal sealed class ImportUseCases(ConfigurationImportService service, ContractReader contracts, BindingSourceImport? sources)
{
    internal async ValueTask<object> ExecuteAsync(AuthenticatedControlRequest request, JsonElement body, CancellationToken cancellation)
    {
        request.Require(ControlCapability.ConfigurationEdit);
        contracts.RequireParsedSchema(body, "control-configuration-import.schema.json");
        var selection = new ConfigurationImportRequest(ControlRequestBody.Uuid(body.GetProperty("operationId")),
            ControlRequestBody.Uuid(body.GetProperty("bindingId")), body.GetProperty("expectedBindingRevision").GetInt64(),
            body.GetProperty("expectedScriptRevision").GetInt64(), body.GetProperty("resources").EnumerateArray().Select(item =>
                new ConfigurationImportResource(item.GetProperty("resourceId").GetString()!, item.GetProperty("expectedRevision").GetInt64())).ToImmutableArray()) {
                CandidateId = body.TryGetProperty("candidateId", out var candidate) ? candidate.GetString() : null,
                ExpectedInstalledRevision = body.TryGetProperty("expectedInstalledRevision", out var installed) ? installed.GetInt64() : null
            };
        request.Require(ControlCapability.ConfigurationEdit);
        var result = selection.CandidateId is null ? service.Import(request.SubjectId, selection, DateTimeOffset.UtcNow, cancellation, false, null, null) :
            await (sources ?? throw new ConfigurationException("configuration_source_unavailable")).ImportAsync(request.SubjectId, selection,
                () => request.Require(ControlCapability.ConfigurationEdit), cancellation);
        return new { result.OperationId, result.IsNew,
            resources = result.Items.Select(item => new { item.Saved.Address, item.Saved.Revision, item.HasChanges }).ToArray() };
    }
}

[SupportedOSPlatform("windows")]
internal sealed class SourceUseCases(ScriptSourceService sources, ContractReader contracts)
{
    internal object InspectRoot(AuthenticatedControlRequest request, JsonElement body, CancellationToken cancellation)
    {
        void Current() => request.Require(ControlCapability.AutomationRead);
        Current();
        var command = contracts.ReadParsed<ControlScriptRoot>(body, "control-script-root.schema.json");
        var exists = sources.IsRootDirectory(command.RootPath, Current, cancellation);
        return new { rootPath = command.RootPath, isDirectory = exists };
    }

    internal async ValueTask<object> DiscoverAsync(AuthenticatedControlRequest request, JsonElement body, CancellationToken cancellation)
    {
        void Current()
        {
            request.Require(ControlCapability.ConfigurationRead);
        }
        Current();
        var command = contracts.ReadParsed<ControlScriptSource>(body, "control-script-source.schema.json");
        try
        {
            var result = await sources.DiscoverAsync(Guid.Parse(command.OperationId), command.ExtensionId,
                command.ExpectedInstalledRevision, command.RootPath, Current, cancellation, command.Purpose == "edit");
            Current();
            return new { rootPath = command.RootPath, installedRevision = command.ExpectedInstalledRevision, discovery = result };
        }
        catch (IOException error) when (error.Message.StartsWith("script_source_", StringComparison.Ordinal) ||
            error.Message.StartsWith("project_", StringComparison.Ordinal) || error.Message.StartsWith("extension_", StringComparison.Ordinal))
        { throw new ControlRequestException(409, error.Message); }
    }
}
