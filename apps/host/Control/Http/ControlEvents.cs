using System.Runtime.Versioning;
using NexusPipeline.Core.Control;
using NexusPipeline.Host.Control.Events;

namespace NexusPipeline.Host.Control.Http;

[SupportedOSPlatform("windows")]
internal sealed class ControlEvents(ControlAuthentication authority, ControlEventFeed feed)
{
    internal void Map(WebApplication app)
    {
        app.MapGet("/control/v1/events/snapshot", (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.StatusRead);
            request.Require(ControlCapability.NotificationsRead);
            Query(context);
            return Results.Json(feed.Snapshot());
        });
        app.MapGet("/control/v1/events", async (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.StatusRead);
            request.Require(ControlCapability.NotificationsRead);
            var query = Query(context, "streamId", "afterSequence");
            var stream = ControlQueryValues.Id(query.Text("streamId") ?? "");
            var after = query.LongInteger("afterSequence", -1);
            if (after is < 0 or > 9007199254740991) throw new ControlRequestException(400, "query_invalid");
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers.CacheControl = "no-store";
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, app.Lifetime.ApplicationStopping);
            var lastSent = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                await SendAsync(": connected\n\n");
                while (!deadline.IsCancellationRequested)
                {
                    Require();
                    var changed = feed.ObserveChange();
                    var values = feed.Read(stream, after, capture: false);
                    foreach (var value in values)
                    {
                        await SendAsync(value.Frame);
                        after = value.Sequence;
                        if (value.Kind == "resync") return;
                    }
                    if (values.Count > 0) lastSent = System.Diagnostics.Stopwatch.GetTimestamp();
                    var heartbeat = TimeSpan.FromSeconds(25) - System.Diagnostics.Stopwatch.GetElapsedTime(lastSent);
                    if (heartbeat > TimeSpan.Zero)
                    {
                        try { await changed.WaitAsync(heartbeat, deadline.Token); continue; }
                        catch (TimeoutException) { }
                    }
                    await SendAsync(": keepalive\n\n");
                    lastSent = System.Diagnostics.Stopwatch.GetTimestamp();
                }
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
            catch (TimeoutException) { context.Abort(); }

            void Require()
            {
                request.Require(ControlCapability.StatusRead);
                request.Require(ControlCapability.NotificationsRead);
            }

            async Task SendAsync(string frame)
            {
                Require();
                using var write = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                write.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    await context.Response.WriteAsync(frame, write.Token);
                    await context.Response.Body.FlushAsync(write.Token);
                }
                catch (OperationCanceledException) when (!deadline.IsCancellationRequested && write.IsCancellationRequested)
                { throw new TimeoutException("control_event_write_deadline"); }
            }
        }).WithMetadata(ControlRequestLimits.EventSubscription);
    }
    private static ControlQueryValues Query(HttpContext context, params string[] names)
    { var query = new ControlQueryValues(context.Request.Query, names); query.Validate(256); return query; }
}

internal sealed class ControlRequestLimits
{
    private enum Lane { Subscription, Stream }
    private sealed record Admission(Lane Lane);

    internal static object EventSubscription { get; } = new Admission(Lane.Subscription);
    internal static object ResponseStream { get; } = new Admission(Lane.Stream);

    // Keep the existing total budget at 32 and reserve separate capacity for short controls.
    private readonly SemaphoreSlim _controls = new(16, 16);
    private readonly SemaphoreSlim _subscriptions = new(8, 8);
    private readonly SemaphoreSlim _streams = new(8, 8);

    internal async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var budget = context.GetEndpoint()?.Metadata.GetMetadata<Admission>()?.Lane switch
        {
            Lane.Subscription => _subscriptions,
            Lane.Stream => _streams,
            _ => _controls
        };
        if (!await budget.WaitAsync(0, context.RequestAborted))
        {
            context.Response.Headers.CacheControl = "no-store";
            await ControlErrors.Result(503, "control_busy", default).ExecuteAsync(context); return;
        }
        try { await next(context); }
        finally { budget.Release(); }
    }
}
