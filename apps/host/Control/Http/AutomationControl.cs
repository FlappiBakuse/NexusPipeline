using NexusPipeline.Core.Control;
using NexusPipeline.Core.Automation;
using NexusPipeline.Host.Control.Automation;
using NexusPipeline.Host.Control.Configuration;
using NexusPipeline.Host.Control.Notifications;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Configuration;
using System.Runtime.Versioning;
using System.Text.Json;

namespace NexusPipeline.Host.Control.Http;

[SupportedOSPlatform("windows")]
internal sealed class AutomationControl(ControlAuthentication authority, AutomationUseCases useCases, AutomationControlCodec codec,
    AccountSummaries summaries, BindingDrafts? drafts)
{
    internal void Map(WebApplication app)
    {
        app.MapGet("/control/v1/automation/scripts/{id:guid}/icon", (HttpContext context, Guid id) =>
        {
            var request = authority.Require(context, ControlCapability.AutomationRead);
            new ControlQueryValues(context.Request.Query).Validate(256);
            var image = useCases.ReadScriptIcon(request, id);
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            return image is null ? Results.NoContent() : Results.Bytes(image, "image/png");
        }).WithMetadata(ControlRequestLimits.ResponseStream);
        app.MapGet("/control/v1/automation/users/summary", (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.AutomationRead);
            var query = new ControlQueryValues(context.Request.Query); query.Validate(256);
            return Results.Json(summaries.Read(request), NotificationUseCases.Json);
        });
        app.MapGet("/control/v1/automation/resolve", (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.AutomationRead);
            var query = new ControlQueryValues(context.Request.Query, "kind", "value"); query.Validate(256);
            return Results.Json(useCases.Resolve(request, query.Text("kind") ?? "", query.Text("value") ?? ""), NotificationUseCases.Json);
        });
        app.MapGet("/control/v1/automation", (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.AutomationRead);
            var query = new ControlQueryValues(context.Request.Query); query.Validate(256);
            return Results.Json(useCases.Read(request), NotificationUseCases.Json);
        });
        app.MapGet("/control/v1/automation/bindings/{bindingId}/effective", (HttpContext context, string bindingId) =>
        {
            var request = authority.Require(context, ControlCapability.AutomationRead);
            var query = new ControlQueryValues(context.Request.Query); query.Validate(256);
            return Results.Json(useCases.BindingEffective(request, ControlQueryValues.Id(bindingId)), NotificationUseCases.Json);
        });
        app.MapGet("/control/v1/scheduling", (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.SchedulingRead);
            var query = new ControlQueryValues(context.Request.Query); query.Validate(256);
            return Results.Json(useCases.Schedules(request), NotificationUseCases.Json);
        });
        app.MapPost("/control/v1/automation/change", async (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.AutomationWrite);
            var query = new ControlQueryValues(context.Request.Query); query.Validate(256);
            using var body = await ControlRequestBody.ReadAsync(context, 2097152);
            var command = codec.ReadParsed(body.Root);
            return Change(request, command, null);
        });
        app.MapPost("/control/v1/automation/reorder", async (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.AutomationWrite);
            new ControlQueryValues(context.Request.Query).Validate(256);
            using var body = await ControlRequestBody.ReadAsync(context, 2097152);
            return Results.Json(useCases.Reorder(request, codec.ReadReorder(body.Root)), NotificationUseCases.Json);
        });
        app.MapPost("/control/v1/automation/change-drafts", async (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.AutomationWrite);
            request.Require(ControlCapability.ConfigurationEdit);
            new ControlQueryValues(context.Request.Query).Validate(256);
            using var body = await ControlRequestBody.ReadAsync(context, 2097152);
            ControlRequestBody.RequireMembers(body.Root, "change", "candidates");
            if (!body.Root.TryGetProperty("change", out var change) || change.ValueKind != JsonValueKind.Object ||
                !body.Root.TryGetProperty("candidates", out var values) || values.ValueKind != JsonValueKind.Array ||
                values.GetArrayLength() is < 1 or > 32)
                throw new ControlRequestException(400, "configuration_draft_selection_invalid");
            var ids = values.EnumerateArray().Select(value => ControlRequestBody.Uuid(value)).ToArray();
            if (drafts is null) throw new ControlRequestException(503, "configuration_draft_unavailable");
            return Change(request, codec.ReadParsed(change), ids);
        });
    }
    private IResult Change(AuthenticatedControlRequest request, AutomationControlChange command, IReadOnlyList<Guid>? ids)
    {
        try { return Results.Json(useCases.Change(request, command, ids, drafts), NotificationUseCases.Json); }
        catch (EmulatorInUseException error)
        { return ControlErrors.EmulatorInUse(error, request.Visible().Any(item => item.Id == ControlCapability.AutomationRead)); }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class ScriptSourceControl(ControlAuthentication authority, SourceUseCases sources)
{
    internal void Map(WebApplication app)
    {
        app.MapPost("/control/v1/automation/scripts/root", async (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.AutomationRead);
            new ControlQueryValues(context.Request.Query).Validate(256);
            using var body = await ControlRequestBody.ReadAsync(context, 2097152);
            return Results.Json(sources.InspectRoot(request, body.Root, context.RequestAborted), NotificationUseCases.Json);
        });
        app.MapPost("/control/v1/automation/scripts/discover", async (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.ConfigurationRead);
            new ControlQueryValues(context.Request.Query).Validate(256);
            using var body = await ControlRequestBody.ReadAsync(context, 2097152);
            var result = await sources.DiscoverAsync(request, body.Root, context.RequestAborted);
            return Results.Json(result, NotificationUseCases.Json);
        });
    }
}
