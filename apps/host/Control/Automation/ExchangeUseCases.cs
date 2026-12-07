using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Control;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Automation;

namespace NexusPipeline.Host.Control.Automation;

[SupportedOSPlatform("windows")]
internal sealed class ExchangeUseCases(AutomationDefinitionService definitions, AutomationImportService imports, AutomationBundleCodec codec)
{
    internal object Import(AuthenticatedControlRequest request, string action, JsonElement root)
    {
        request.Require(ControlCapability.AutomationExchange);
        static AutomationImportPathBody[] Paths(JsonElement paths) => paths.EnumerateArray().Select(item => new AutomationImportPathBody(
            item.GetProperty("id").GetString()!, item.GetProperty("path").GetString()!)).ToArray();
        return Import(request, action, new AutomationImportBody("nexus.control.automation-import", 1, action, root.GetProperty("operationId").GetString()!,
            root.GetProperty("expectedRevision").GetInt64(), root.TryGetProperty("previewDigest", out var digest) ? digest.GetString()! : "",
            root.GetProperty("bundle"), Paths(root.GetProperty("roots")), Paths(root.GetProperty("attachments"))));
    }

    internal object Import(AuthenticatedControlRequest request, string action, AutomationImportBody body)
    {
        request.Require(ControlCapability.AutomationExchange);
        var operation = ControlRequestBody.Uuid(body.OperationId);
        var revision = body.ExpectedRevision;
        var roots = body.Roots.ToDictionary(value => ControlRequestBody.Uuid(value.Id), value => value.Path);
        var input = Encoding.UTF8.GetBytes(body.Bundle.GetRawText());
        var files = body.Attachments.ToDictionary(value => ControlRequestBody.Uuid(value.Id), value => value.Path);
        if (request.Origin != ControlOrigin.Local && files.Count != 0) throw new UnauthorizedAccessException();
        if (action == "apply")
        {
            var replay = imports.ReadAccepted(operation, request.SubjectId, input, roots, revision, body.PreviewDigest);
            if (replay is not null) return replay;
        }
        var parsed = codec.Decode(input, roots, revision);
        AutomationUseCases.RequireLocalDeclarations(request, parsed.Definitions, definitions.ReadDeclarations);
        request.Require(ControlCapability.AutomationExchange);
        if (action == "apply")
            return imports.Apply(operation, request.SubjectId, input, roots, revision,
                body.PreviewDigest, files, CancellationToken.None);
        var preview = imports.Preview(operation, input, roots, revision);
        return new { preview.OperationId, preview.InputDigest, preview.PreviewDigest, preview.ExpectedRevision,
            requestDigest = imports.PreviewRequestDigest(preview, request.SubjectId, roots), preview.CanApply, preview.Paths, preview.Problems };
    }
    internal AutomationImportResult? ReadImport(AuthenticatedControlRequest request, Guid operation, string digest)
    {
        request.Require(ControlCapability.AutomationExchange);
        request.Require(ControlCapability.OperationsRead);
        return imports.ReadResult(operation, request.SubjectId, digest);
    }
    internal void RequireRevision(long revision)
    {
        if (definitions.ReadRevision() != revision) throw new NexusPipeline.Core.Automation.AutomationConflictException();
    }

    internal PreparedAutomationExport Export(AuthenticatedControlRequest request, long revision, Guid? template)
    {
        request.Require(ControlCapability.AutomationExchange);
        RequireRevision(revision);
        var prepared = imports.PrepareExport(DateTimeOffset.UtcNow, template);
        try
        {
            RequireRevision(revision);
            request.Require(ControlCapability.AutomationExchange);
            return prepared;
        }
        catch { prepared.Dispose(); throw; }
    }
}
