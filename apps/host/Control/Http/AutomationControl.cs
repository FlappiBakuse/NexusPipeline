using System.Collections.Immutable;
using NexusPipeline.Platform.Serialization;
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
internal sealed class AutomationControl
{
    private readonly ControlAuthentication authority;
    private readonly AutomationUseCases useCases;
    private readonly AccountSummaries summaries;
    private readonly BindingDrafts? drafts;

    internal AutomationControl(ControlAuthentication authority, AutomationUseCases useCases, AutomationControlCodec codec,
    AccountSummaries summaries, BindingDrafts? drafts)
    {
        this.authority = authority;
        this.useCases = useCases;
        this.summaries = summaries;
        this.drafts = drafts;
    }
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
            var body = await ControlRequestBody.ReadAsync(context, 2097152, ControlRequestJson.Default.ControlAutomationChange);
            return Change(request, body.Decode(), null);
        });
        app.MapPost("/control/v1/automation/reorder", async (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.AutomationWrite);
            new ControlQueryValues(context.Request.Query).Validate(256);
            var body = (await ControlRequestBody.ReadAsync(context, 2097152, ControlRequestJson.Default.ControlAutomationReorder)).Validate();
            var kind = Enum.Parse<AutomationDefinitionKind>(body.Kind, ignoreCase: true);
            var ordered = new AutomationReorder(body.ExpectedCatalogRevision, kind,
                body.Ids.Select(ControlRequestBody.Uuid).ToImmutableArray())
            {
                GroupId = body.GroupId is { } group ? ControlRequestBody.Uuid(group) : null
            };
            return Results.Json(useCases.Reorder(request, new(ControlRequestBody.Uuid(body.OperationId), ordered)), NotificationUseCases.Json);
        });
        app.MapPost("/control/v1/automation/change-drafts", async (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.AutomationWrite);
            request.Require(ControlCapability.ConfigurationEdit);
            new ControlQueryValues(context.Request.Query).Validate(256);
            var body = await ControlRequestBody.ReadAsync(context, 2097152, ControlRequestJson.Default.AutomationDraftChangeBody);
            if (body.Candidates.Count is < 1 or > 32)
                throw new ControlRequestException(400, "configuration_draft_selection_invalid");
            var ids = body.Candidates.Select(ControlRequestBody.Uuid).ToArray();
            if (drafts is null) throw new ControlRequestException(503, "configuration_draft_unavailable");
            return Change(request, body.Change.Decode(), ids);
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
            var body = await ControlRequestBody.ReadAsync(context, 2097152, ControlRequestJson.Default.ScriptRootBody);
            return Results.Json(sources.InspectRoot(request, body, context.RequestAborted), NotificationUseCases.Json);
        });
        app.MapPost("/control/v1/automation/scripts/discover", async (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.ConfigurationRead);
            new ControlQueryValues(context.Request.Query).Validate(256);
            var body = await ControlRequestBody.ReadAsync(context, 2097152, ControlRequestJson.Default.ControlScriptSource);
            var result = await sources.DiscoverAsync(request, body, context.RequestAborted);
            return Results.Json(result, NotificationUseCases.Json);
        });
    }
}
