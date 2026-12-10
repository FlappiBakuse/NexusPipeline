using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Control;
using NexusPipeline.Host.Control.Notifications;
using NexusPipeline.Host.Lifecycle;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Host.Control.Http;

[SupportedOSPlatform("windows")]
internal sealed class DebugControl(ControlAuthentication authority, RuntimeConfigStore configuration,
    DebugSessionState session, InstanceLease lease, HostServiceRestart serviceRestart, DebugColdRestart restart,
    DebugRunningProjection running, DebugExecutionSimulator? execution)
{
    private const string Route = "/control/v1/debug";

    internal void Map(WebApplication app)
    {
        app.MapGet(Route + "/state", (HttpContext context) =>
        {
            RequireLocal(context, ControlCapability.SettingsRead);
            if (!configuration.Read(true).DebugEnabled) return Results.Json(new { debugEnabled = false });
            var generation = !serviceRestart.IsRestart || serviceRestart.IsReady ? lease.StartupGeneration : (Guid?)null;
            var settings = execution?.Settings;
            return Results.Json(new { debugEnabled = true, lease.Instance.InstanceId, generation,
                operationId = serviceRestart.PreviousDebug?.OperationId, session.ActiveProfile, session.HistoryScale, session.SeedMode,
                session.Seed, hasRealBackup = session.BackupSummary is not null, session.BackupSummary,
                runningSimulation = running.State, executionSpeed = settings?.ExecutionSpeed,
                executionOutcome = settings?.ExecutionOutcome }, NotificationUseCases.Json);
        });
        app.MapPost(Route + "/profile", (Delegate)ProfileAsync);
        app.MapPost(Route + "/running", (Delegate)RunningAsync);
    }

    private async Task<IResult> ProfileAsync(HttpContext context)
    {
        RequireWrite(context);
        using var body = await ControlRequestBody.ReadAsync(context, 2048);
        ControlRequestBody.RequireMembers(body.Root, "profile", "historyScale", "seedMode", "regenerate");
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
        var accepted = await restart.AcceptAsync(context.Response, profile, historyScale, seedMode, regenerate);
        return Results.Json(new { accepted.OperationId, accepted.InstanceId, accepted.TargetProfile }, NotificationUseCases.Json,
            statusCode: StatusCodes.Status202Accepted);
    }

    private async Task<IResult> RunningAsync(HttpContext context)
    {
        RequireWrite(context);
        if (execution is null) throw new ControlRequestException(409, "debug_simulation_required");
        using var body = await ControlRequestBody.ReadAsync(context, 2048);
        ControlRequestBody.RequireMembers(body.Root, "enabled", "scene", "executionSpeed", "executionOutcome");
        var hasScene = body.Root.TryGetProperty("scene", out _);
        var hasEnabled = body.Root.TryGetProperty("enabled", out _);
        if (hasScene != hasEnabled) throw Invalid();
        var enabled = hasScene && Boolean(body.Root, "enabled");
        var scene = !hasScene ? DebugRunningScene.Mid : Text(body.Root, "scene") switch
        {
            "mid" => DebugRunningScene.Mid, "retry" => DebugRunningScene.Retry,
            "finish" => DebugRunningScene.Finish, _ => throw Invalid()
        };
        var speed = !body.Root.TryGetProperty("executionSpeed", out _) ? (DebugExecutionSpeed?)null : Text(body.Root, "executionSpeed") switch
        {
            "instant" => DebugExecutionSpeed.Instant, "fast" => DebugExecutionSpeed.Fast,
            "realistic" => DebugExecutionSpeed.Realistic, _ => throw Invalid()
        };
        var outcome = !body.Root.TryGetProperty("executionOutcome", out _) ? (DebugExecutionOutcome?)null : Text(body.Root, "executionOutcome") switch
        {
            "seeded" => DebugExecutionOutcome.Seeded, "succeed" => DebugExecutionOutcome.Succeed,
            "retry" => DebugExecutionOutcome.Retry, "fail" => DebugExecutionOutcome.Fail, _ => throw Invalid()
        };
        if (!hasScene && speed is null && outcome is null) throw Invalid();
        var settings = execution.Configure(speed, outcome);
        var snapshot = hasScene ? running.Set(enabled, scene) : (running.State, running.Revision);
        return Results.Json(new { runningSimulation = snapshot.Item1, executionRevision = snapshot.Item2,
            settings.ExecutionSpeed, settings.ExecutionOutcome }, NotificationUseCases.Json);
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
