using NexusPipeline.Core.Control;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Host.Control.Notifications;
using NexusPipeline.Host.Lifecycle;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using NexusPipeline.Platform.Serialization.Protocol;

namespace NexusPipeline.Host.Control.Http;

[SupportedOSPlatform("windows")]
internal sealed class HostUpdateControl
{
    private readonly ControlAuthentication authority;
    private readonly HostUpdateService updates;

    internal HostUpdateControl(ControlAuthentication authority, HostUpdateService updates, ContractReader contracts)
    {
        this.authority = authority;
        this.updates = updates;
    }
    internal void Map(WebApplication app)
    {
        app.MapGet("/control/v1/maintenance/feed/{channel}", (HttpContext context, string channel) =>
        {
            _ = authority.Require(context, ControlCapability.MaintenanceRead); Query(context);
            if (!updates.IsSimulation) HostMaintenanceController.RequireProductUpdates();
            var feed = updates.ReadCached(Channel(channel));
            // An empty cache still needs a JSON body for the strict control client.
            return feed is null ? (IResult)Results.Text("null", "application/json")
                : Results.Json(feed, NotificationUseCases.Json);
        });
        app.MapPost("/control/v1/maintenance/feed/{channel}/refresh", async (HttpContext context, string channel) =>
        {
            var request = authority.Require(context, ControlCapability.MaintenanceWrite); Query(context); Empty(context);
            if (!updates.IsSimulation) HostMaintenanceController.RequireProductUpdates();
            return Results.Json(await updates.RefreshAsync(request.SubjectId, Channel(channel), context.RequestAborted),
                NotificationUseCases.Json);
        });
        app.MapPost("/control/v1/maintenance/prepare", async (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.MaintenanceWrite); Query(context);
            if (!updates.IsSimulation) HostMaintenanceController.RequireProductUpdates();
            var body = (await ControlRequestBody.ReadAsync(context, 2097152, ControlRequestJson.Default.ControlMaintenancePrepare)).Validate();
            return Results.Json(await updates.PrepareAsync(Parse(body, request.SubjectId), context.RequestAborted, null),
                NotificationUseCases.Json, statusCode: 202);
        });
    }

    private static HostUpdateRequest Parse(ControlMaintenancePrepare value, string subject) =>
        new(ControlRequestBody.Uuid(value.OperationId), subject,
            new(Channel(value.Feed.Channel), value.Feed.Sequence, value.Feed.Sha256),
            value.HostVersion, value.Timing switch
            { "now" => HostUpdateTiming.Now, "nextStartup" => HostUpdateTiming.NextStartup,
                "whenIdle" => HostUpdateTiming.WhenIdle, _ => throw Invalid() },
            new(value.Window.Mode switch
            { "desktop" => UpdateWindowMode.Desktop, "browser" => UpdateWindowMode.Browser,
                "headless" => UpdateWindowMode.Headless, _ => throw Invalid() },
                value.Window.Visible, value.Window.Route));

    private static HostUpdateChannel Channel(string value) => value switch
    { "stable" => HostUpdateChannel.Stable, "prerelease" => HostUpdateChannel.Prerelease, _ => throw Invalid() };
    private static void Query(HttpContext context)
    { if (context.Request.QueryString.HasValue) throw new ControlRequestException(400, "request_query_invalid"); }
    private static void Empty(HttpContext context)
    { if (context.Request.ContentLength is not (null or 0) || context.Request.Headers.TransferEncoding.Count != 0) throw new ControlRequestException(400, "request_body_invalid"); }
    private static ControlRequestException Invalid() => new(400, "maintenance_request_invalid");
}

[SupportedOSPlatform("windows")]
internal sealed class MaintenanceControl(ControlAuthentication authority, HostMaintenanceController maintenance, HostServiceRestart restart)
{
    internal sealed class RestartAdmissionAttribute : Attribute;

    internal void Map(WebApplication app)
    {
        app.MapPost("/control/v1/maintenance/restart/{operationId}", [RestartAdmission] async (HttpContext context, string operationId) =>
        {
            var request = authority.Require(context, ControlCapability.MaintenanceRestart); Query(context);
            if (context.Request.ContentLength is not (null or 0) || context.Request.Headers.TransferEncoding.Count != 0)
                throw new ControlRequestException(400, "request_body_invalid");
            var operation = ControlQueryValues.Id(operationId);
            try
            {
                var origin = context.Request.Headers.Origin.Count == 1 ? context.Request.Headers.Origin[0]!
                    : new Uri(context.Request.Scheme + "://" + context.Request.Host.Value).GetLeftPart(UriPartial.Authority);
                return Results.Json(await maintenance.RestartAsync(operation, origin, request, context.Response, request.Cancellation),
                    NotificationUseCases.Json, statusCode: 202);
            }
            catch (IOException error) when (error.Message == "maintenance_handoff_unavailable")
            { return ControlErrors.Reported(409, "host_restart_unavailable", "restart", error, operation, default); }
            catch (System.ComponentModel.Win32Exception error)
            { return ControlErrors.Reported(409, "host_restart_port_unavailable", "restart-listener", error, operation, default); }
        });
        app.MapGet("/control/v1/maintenance/restart/{operationId}", (HttpContext context, string operationId) =>
        {
            _ = authority.Require(context, ControlCapability.MaintenanceRestart); Query(context);
            var ready = restart.Read(ControlQueryValues.Id(operationId));
            return ready is null ? Results.NotFound() : Results.Json(ready, NotificationUseCases.Json);
        });
        app.MapGet("/control/v1/maintenance/restart-observer.js", (HttpContext context) =>
        {
            Query(context);
            var origin = new Uri(context.Request.Scheme + "://" + context.Request.Host.Value);
            context.Response.Headers.ContentSecurityPolicy =
                $"default-src 'none'; connect-src 'self' {origin.Scheme}://{origin.IdnHost}:*";
            return Results.Text(RestartObserver, "text/javascript");
        });
        app.MapGet("/control/v1/maintenance/operations/{operationId}", (HttpContext context, string operationId) =>
        {
            var request = authority.Require(context, ControlCapability.MaintenanceRead); Query(context);
            var value = maintenance.Read(ControlQueryValues.Id(operationId), request.SubjectId);
            return value is null ? Results.NotFound() : Results.Json(value, NotificationUseCases.Json);
        });
        app.MapPost("/control/v1/maintenance/operations/{operationId}/{action}", async (HttpContext context, string operationId, string action) =>
        {
            var request = authority.Require(context, ControlCapability.MaintenanceWrite); Query(context);
            if (action is not ("start" or "cancel")) throw new ControlRequestException(404, "control_not_found");
            if (context.Request.ContentLength is not (null or 0) || context.Request.Headers.TransferEncoding.Count != 0)
                throw new ControlRequestException(400, "request_body_invalid");
            var id = ControlQueryValues.Id(operationId);
            var value = action == "start" ? await maintenance.StartAsync(id, request.SubjectId, context.RequestAborted, null)
                : maintenance.Cancel(id, request.SubjectId);
            return value is null ? Results.NotFound() : Results.Json(value, NotificationUseCases.Json,
                statusCode: action == "start" ? 202 : 200);
        });
    }
    private static void Query(HttpContext context)
    { if (context.Request.QueryString.HasValue) throw new ControlRequestException(400, "request_query_invalid"); }

    private const string RestartObserver = """
        self.onmessage = async ({ data: { reply: expected, authorization } }) => {
          self.onmessage = null;
          if (!/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/.test(expected.operationId) ||
              !Number.isInteger(expected.port) || expected.port < 1 || expected.port > 65535) {
            self.postMessage('unavailable');
            return;
          }
          const url = new URL('/control/v1/maintenance/restart/' + expected.operationId, self.location.origin);
          url.port = expected.port;
          const deadline = AbortSignal.timeout(45000);
          const headers = authorization ? { Authorization: authorization } : {};
          while (!deadline.aborted) {
            try {
              const response = await fetch(url, { headers, cache: 'no-store', credentials: 'omit', redirect: 'error',
                signal: AbortSignal.any([deadline, AbortSignal.timeout(2500)]) });
              if (response.status === 401 || response.status === 403) {
                self.postMessage('denied');
                return;
              }
              if (response.ok) {
                const actual = await response.json();
                if (actual.state === 'ready' && ['instanceId', 'operationId', 'processId', 'port']
                  .every(key => expected[key] === actual[key])) {
                  self.postMessage('ready');
                  return;
                }
              }
            } catch (error) {
              if (deadline.aborted) break;
              if (!(error instanceof TypeError || error instanceof SyntaxError || error.name === 'TimeoutError')) {
                self.postMessage('unavailable');
                return;
              }
            }
            await new Promise(resolve => setTimeout(resolve, 250));
          }
          self.postMessage('unavailable');
        };
        self.postMessage('listening');
        """;
}
