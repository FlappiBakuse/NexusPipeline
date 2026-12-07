using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Control;
using NexusPipeline.Host.Control.Notifications;
using NexusPipeline.Host.Lifecycle;
using NexusPipeline.Platform.Settings;

namespace NexusPipeline.Host.Control.Http;

[SupportedOSPlatform("windows")]
internal sealed class DebugControl(ControlAuthentication authority, RuntimeConfigStore configuration,
    DebugSessionState session, DebugColdRestart restart, DebugRunningProjection running)
{
    private const string Route = "/control/v1/debug";

    internal void Map(WebApplication app)
    {
        app.MapGet(Route + "/state", (HttpContext context) =>
        {
            RequireLocal(context, ControlCapability.SettingsRead);
            if (!configuration.Read(true).DebugEnabled) return Results.Json(new { debugEnabled = false });
            return Results.Json(new { debugEnabled = true, session.ActiveProfile, session.HistoryScale, session.SeedMode,
                session.Seed, hasRealBackup = session.BackupSummary is not null, session.BackupSummary,
                runningSimulation = running.State }, NotificationUseCases.Json);
        });
        app.MapPost(Route + "/profile", (Delegate)ProfileAsync);
        app.MapPost(Route + "/running", (Delegate)RunningAsync);
    }

    private async Task<IResult> ProfileAsync(HttpContext context)
    {
        RequireWrite(context);
        using var body = await ControlRequestBody.ReadAsync(context, 2048);
        ControlRequestBody.RequireMembers(body.Root, "profile", "historyScale", "seedMode", "regenerate", "window");
        var profile = Text(body.Root, "profile") switch
        {
            "off" => DebugProfile.Off, "empty" => DebugProfile.Empty,
            "light" => DebugProfile.Light, "heavy" => DebugProfile.Heavy, _ => throw Invalid()
        };
        var seedMode = Text(body.Root, "seedMode") switch
        {
            "fixed" => DebugSeedMode.Fixed, "random" => DebugSeedMode.Random, _ => throw Invalid()
        };
        if (!body.Root.TryGetProperty("historyScale", out var scale) || scale.ValueKind != JsonValueKind.Number ||
            !scale.TryGetInt32(out var historyScale) || historyScale is not (600 or 2000)) throw Invalid();
        var regenerate = body.Root.TryGetProperty("regenerate", out _) && Boolean(body.Root, "regenerate");
        var accepted = restart.Accept(context.Response, profile, historyScale, seedMode, regenerate, ReadWindow(body.Root));
        return Results.Json(new { accepted.OperationId, accepted.InstanceId, accepted.TargetProfile }, NotificationUseCases.Json,
            statusCode: StatusCodes.Status202Accepted);
    }

    private static (bool Visible, string Route)? ReadWindow(JsonElement body)
    {
        if (!body.TryGetProperty("window", out var window)) return null;
        ControlRequestBody.RequireMembers(window, "visible", "route");
        return (Boolean(window, "visible"), DebugColdRestart.NormalizeWindowRoute(Text(window, "route")) ?? throw Invalid());
    }

    private async Task<IResult> RunningAsync(HttpContext context)
    {
        RequireWrite(context);
        if (!session.IsSimulation) throw new ControlRequestException(409, "debug_simulation_required");
        using var body = await ControlRequestBody.ReadAsync(context, 2048);
        ControlRequestBody.RequireMembers(body.Root, "enabled", "scene");
        var enabled = Boolean(body.Root, "enabled");
        var scene = Text(body.Root, "scene") switch
        {
            "mid" => DebugRunningScene.Mid, "retry" => DebugRunningScene.Retry,
            "finish" => DebugRunningScene.Finish, _ => throw Invalid()
        };
        var snapshot = running.Set(enabled, scene);
        return Results.Json(new { runningSimulation = snapshot.State, executionRevision = snapshot.Revision }, NotificationUseCases.Json);
    }

    private void RequireWrite(HttpContext context)
    {
        RequireLocal(context, ControlCapability.SettingsWrite);
        if (!configuration.Read(true).DebugEnabled) throw new ControlRequestException(404, "debug_disabled");
    }

    private void RequireLocal(HttpContext context, ControlCapability capability)
    {
        if (authority.Require(context, capability).Origin != ControlOrigin.Local || !RequestAuthority.IsAllowed(context))
            throw new UnauthorizedAccessException();
        if (context.Request.QueryString.HasValue) throw Invalid();
    }

    private static string? Text(JsonElement root, string name) => root.TryGetProperty(name, out var member) &&
        member.ValueKind == JsonValueKind.String ? member.GetString() : throw Invalid();

    private static bool Boolean(JsonElement root, string name) => root.TryGetProperty(name, out var member) &&
        member.ValueKind is JsonValueKind.True or JsonValueKind.False ? member.GetBoolean() : throw Invalid();

    private static ControlRequestException Invalid() => new(400, "debug_request_invalid");
}

internal sealed class DebugOfflineHttp : HttpMessageHandler
{
    internal static HttpClient Create() => new(new DebugOfflineHttp());

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromException<HttpResponseMessage>(new HttpRequestException(DebugSessionState.Blocked));

}
