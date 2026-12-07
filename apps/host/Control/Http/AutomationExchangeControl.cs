using System.Runtime.Versioning;
using System.Security.Cryptography;
using NexusPipeline.Core.Control;
using NexusPipeline.Host.Control.Automation;
using NexusPipeline.Host.Control.Notifications;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Host.Control.Http;

[SupportedOSPlatform("windows")]
internal sealed class AutomationExchangeControl
{
    private readonly ControlAuthentication authority;
    private readonly ExchangeUseCases exchange;

    internal AutomationExchangeControl(ControlAuthentication authority, ExchangeUseCases exchange, ContractReader contracts)
    {
        this.authority = authority;
        this.exchange = exchange;
    }
    internal void Map(WebApplication app)
    {
        app.MapGet("/control/v1/automation/import/result/{operationId}", (HttpContext context, string operationId) =>
        {
            var request = authority.Require(context, ControlCapability.OperationsRead);
            var query = Query(context, "requestDigest");
            var result = exchange.ReadImport(request, ControlQueryValues.Id(operationId), query.Digest("requestDigest"));
            return result is null ? Results.NotFound() : Results.Json(result, NotificationUseCases.Json);
        });
        app.MapPost("/control/v1/automation/import/{action}", async (HttpContext context, string action) =>
        {
            if (action is not ("preview" or "apply")) throw new ControlRequestException(404, "control_not_found");
            var request = authority.Require(context, ControlCapability.AutomationExchange);
            Query(context);
            var body = (await ControlRequestBody.ReadAsync(context, 2097152, ControlRequestJson.Default.AutomationImportBody)).Validate();
            if (body.Action != action) throw new ControlRequestException(400, "request_action_invalid");
            var result = exchange.Import(request, action, body);
            return action == "apply" ? Results.Json(result, NotificationUseCases.Json, statusCode: 202)
                : Results.Json(result, NotificationUseCases.Json);
        });
        app.MapGet("/control/v1/automation/export", (HttpContext context) =>
        {
            var query = Query(context, "revision", "templateScriptId");
            using var export = exchange.Export(authority.Require(context, ControlCapability.AutomationExchange),
                query.LongInteger("revision", -1), query.Text("templateScriptId") is { } template ? ControlQueryValues.Id(template) : null);
            using var bundle = StrictJson.Parse(export.ExportBundle());
            return Results.Json(new { bundle = bundle.RootElement.Clone(), export.Attachments }, NotificationUseCases.Json);
        }).WithMetadata(ControlRequestLimits.ResponseStream);
        app.MapGet("/control/v1/automation/export/files", WriteTemplateFiles).WithMetadata(ControlRequestLimits.ResponseStream);
        app.MapGet("/control/v1/automation/export/{assetId}/original", async (HttpContext context, string assetId) =>
        {
            var request = authority.Require(context, ControlCapability.AutomationExchange);
            var query = Query(context, "revision", "templateScriptId", "sourceSha256");
            using var export = exchange.Export(request, query.LongInteger("revision", -1),
                query.Text("templateScriptId") is { } template ? ControlQueryValues.Id(template) : null);
            var id = ControlQueryValues.Id(assetId);
            var asset = export.Attachments.SingleOrDefault(item => item.Id == id && item.Sha256 == query.Digest("sourceSha256"))
                ?? throw new ControlRequestException(404, "automation_attachment_not_found");
            request.Require(ControlCapability.AutomationExchange);
            context.Response.ContentType = "application/octet-stream"; context.Response.ContentLength = asset.SizeBytes;
            await export.CopyAttachmentToAsync(id, context.Response.Body, context.RequestAborted);
        }).WithMetadata(ControlRequestLimits.ResponseStream);
    }
    private async Task WriteTemplateFiles(HttpContext context)
    {
        var request = authority.Require(context, ControlCapability.AutomationExchange);
        var query = Query(context, "revision", "templateScriptId");
        long revision = query.LongInteger("revision", -1);
        var script = ControlQueryValues.Id(query.Text("templateScriptId") ?? "");
        using var export = exchange.Export(request, revision, script);
        var boundary = Guid.NewGuid().ToString("N");
        var response = context.Response;
        var token = context.RequestAborted;
        response.ContentType = $"multipart/form-data; boundary={boundary}";
        async Task BeginFile(string id, string type) => await response.WriteAsync(
            $"--{boundary}\r\nContent-Disposition: form-data; name=\"{id}\"; filename=\"{id}\"\r\nContent-Type: {type}\r\n\r\n", token);
        await BeginFile("bundle", "application/json");
        await response.Body.WriteAsync(export.ExportBundle(), token);
        await response.WriteAsync("\r\n", token);
        foreach (var attachment in export.Attachments)
        {
            request.Require(ControlCapability.AutomationExchange);
            exchange.RequireRevision(revision);
            await BeginFile(attachment.Id.ToString("D"), "application/octet-stream");
            await export.CopyAttachmentToAsync(attachment.Id, response.Body, token);
            await response.WriteAsync("\r\n", token);
        }
        exchange.RequireRevision(revision);
        request.Require(ControlCapability.AutomationExchange);
        await response.WriteAsync($"--{boundary}\r\nContent-Disposition: form-data; name=\"complete\"\r\n\r\n1\r\n--{boundary}--\r\n", token);
    }

    private static ControlQueryValues Query(HttpContext context, params string[] names)
    { var query = new ControlQueryValues(context.Request.Query, names); query.Validate(1024); return query; }
}
