using System.Runtime.Versioning;
using NexusPipeline.Core.Control;
using NexusPipeline.Host.Control.Notifications;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Host.Control.Http;

[SupportedOSPlatform("windows")]
internal sealed class NotificationControl
{
    private readonly ControlAuthentication authority;
    private readonly NotificationUseCases useCases;

    internal NotificationControl(ControlAuthentication authority, NotificationUseCases useCases, ContractReader contracts)
    {
        this.authority = authority;
        this.useCases = useCases;
    }
    internal void Map(WebApplication app)
    {
        app.MapGet("/control/v1/notifications", (HttpContext context) =>
        {
            NoQuery(context);
            return Results.Json(useCases.Read(authority.Require(context, ControlCapability.NotificationsRead)),
                NotificationUseCases.Json);
        });
        app.MapGet("/control/v1/notifications/{taskId}/credentials", (HttpContext context, string taskId) =>
        {
            NoQuery(context);
            if (!Guid.TryParseExact(taskId, "D", out var task) || task == Guid.Empty || taskId != task.ToString("D"))
                throw new ControlRequestException(400, "request_identity_invalid");
            return Results.Json(useCases.Credentials(
                authority.Require(context, ControlCapability.NotificationsRead), task), NotificationUseCases.Json);
        });
        app.MapGet("/control/v1/notifications/test/{operationId}", (HttpContext context, string operationId) =>
        {
            NoQuery(context);
            var request = authority.Require(context, ControlCapability.NotificationsRead);
            if (!Guid.TryParseExact(operationId, "D", out var id) || id == Guid.Empty || operationId != id.ToString("D"))
                throw new ControlRequestException(400, "request_identity_invalid");
            var result = useCases.ReadTest(request, id);
            return result is null ? Results.NotFound() : Results.Json(result, NotificationUseCases.Json);
        });
        foreach (var action in new[] { "save", "delete", "reorder", "limit", "test" })
            MapAction(app, action);
    }

    private void MapAction(WebApplication app, string action) =>
        app.MapPost("/control/v1/notifications/" + action, async (HttpContext context) =>
        {
            NoQuery(context);
            var request = authority.Require(context, NotificationUseCases.Capability(action));
            using var body = await ControlRequestBody.ReadAsync(context, 2097152);
            using var command = NotificationControlCommand.Read(body.Root);
            if (command.Action != action) throw new ControlRequestException(400, "notification_action_mismatch");
            var result = await useCases.ExecuteAsync(request, command);
            if (action == "test")
                return Results.Json(result, NotificationUseCases.Json, statusCode: StatusCodes.Status202Accepted);
            return Results.Json(result, NotificationUseCases.Json);
        });

    private static void NoQuery(HttpContext context)
    {
        if (context.Request.QueryString.HasValue) throw new ControlRequestException(400, "request_query_invalid");
    }
}
