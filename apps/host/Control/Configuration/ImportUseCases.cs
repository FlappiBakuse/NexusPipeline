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
internal sealed class ImportUseCases
{
    private readonly ConfigurationImportService service;
    private readonly BindingSourceImport? sources;

    internal ImportUseCases(ConfigurationImportService service, ContractReader contracts, BindingSourceImport? sources)
    {
        this.service = service;
        this.sources = sources;
    }
    internal ValueTask<object> ExecuteAsync(AuthenticatedControlRequest request, JsonElement body, CancellationToken cancellation)
    {
        request.Require(ControlCapability.ConfigurationEdit);
        return ExecuteAsync(request, ControlRequestJson.Read(body, ControlRequestJson.Default.ControlConfigurationImport), cancellation);
    }

    internal async ValueTask<object> ExecuteAsync(AuthenticatedControlRequest request, ControlConfigurationImport body, CancellationToken cancellation)
    {
        request.Require(ControlCapability.ConfigurationEdit);
        body.Validate();
        var selection = new ConfigurationImportRequest(ControlRequestBody.Uuid(body.OperationId),
            ControlRequestBody.Uuid(body.BindingId), body.ExpectedBindingRevision, body.ExpectedScriptRevision,
            body.Resources.Select(item => new ConfigurationImportResource(item.ResourceId, item.ExpectedRevision)).ToImmutableArray())
        {
            CandidateId = body.CandidateId,
            ExpectedInstalledRevision = body.ExpectedInstalledRevision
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
internal sealed class SourceUseCases
{
    private readonly ScriptSourceService sources;

    internal SourceUseCases(ScriptSourceService sources, ContractReader contracts)
    {
        this.sources = sources;
    }
    internal object InspectRoot(AuthenticatedControlRequest request, JsonElement body, CancellationToken cancellation)
    {
        request.Require(ControlCapability.AutomationRead);
        return InspectRoot(request, ControlRequestJson.Read(body, ControlRequestJson.Default.ScriptRootBody), cancellation);
    }

    internal object InspectRoot(AuthenticatedControlRequest request, ScriptRootBody command, CancellationToken cancellation)
    {
        void Current() => request.Require(ControlCapability.AutomationRead);
        Current();
        command.Validate();
        var exists = sources.IsRootDirectory(command.RootPath, Current, cancellation);
        return new { rootPath = command.RootPath, isDirectory = exists };
    }

    internal ValueTask<object> DiscoverAsync(AuthenticatedControlRequest request, JsonElement body, CancellationToken cancellation)
    {
        request.Require(ControlCapability.ConfigurationRead);
        return DiscoverAsync(request, ControlRequestJson.Read(body, ControlRequestJson.Default.ControlScriptSource), cancellation);
    }

    internal async ValueTask<object> DiscoverAsync(AuthenticatedControlRequest request, ControlScriptSource command, CancellationToken cancellation)
    {
        void Current() => request.Require(ControlCapability.ConfigurationRead);
        Current();
        command.Validate();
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
