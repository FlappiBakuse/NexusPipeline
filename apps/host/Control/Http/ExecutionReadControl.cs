using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Control;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Host.Control.Notifications;

namespace NexusPipeline.Host.Control.Http;

[SupportedOSPlatform("windows")]
internal sealed class ExecutionReadControl(ControlAuthentication authority, ExecutionQueueService execution, LiveLogReader logs,
    DebugRunningProjection? running, ExecutionLogReader? archivedLogs = null)
{
    internal void Map(WebApplication app)
    {
        app.MapGet("/control/v1/execution/active", (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.StatusRead);
            new ControlQueryValues(context.Request.Query).Validate(256);
            if (running is not null)
            {
                var view = running.Read(request.SubjectId);
                return Results.Json(new { view.Revision, view.Items }, NotificationUseCases.Json);
            }
            return Results.Json(new { revision = execution.ProgressRevision, items = execution.ReadActive(request.SubjectId) }, NotificationUseCases.Json);
        });
        const string route = "/control/v1/execution/runs/{runId}/attempts/{attemptId}/logs/{stepId}/{role}/events";
        app.MapGet(route, (Delegate)StreamAsync).WithMetadata(ControlRequestLimits.ResponseStream);
    }

    private async Task StreamAsync(HttpContext context, string runId, string attemptId, string stepId, string role)
    {
        var request = authority.Require(context, ControlCapability.LogsRead);
        new ControlQueryValues(context.Request.Query).Validate(256);
        if (stepId.Length is < 1 or > 120 || stepId.Any(value => !char.IsAsciiLetterOrDigit(value) && value is not ('-' or '_' or '.')))
            throw new ControlRequestException(400, "query_invalid");
        var key = new RunLogKey(ControlQueryValues.Id(runId), ControlQueryValues.Id(attemptId), stepId, ControlQueryValues.Role(role));
        if (running?.Observe(key) is { } synthetic)
        {
            await StreamSimulationAsync(context, request, key, synthetic.Log, synthetic.Retired);
            return;
        }
        LiveLogSubscription subscription;
        try { subscription = logs.Subscribe(key); }
        catch (IOException error) when (error.Message == "run_log_not_active" && archivedLogs is not null)
        {
            await StreamArchivedAsync(context, request, key, archivedLogs);
            return;
        }
        using var active = subscription;
        context.Response.ContentType = "text/event-stream";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            await SendAsync("tail", subscription.InitialTail);
            var available = subscription.Events.WaitToReadAsync(deadline.Token).AsTask();
            while (!deadline.IsCancellationRequested)
            {
                request.Require(ControlCapability.LogsRead);
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
                var keepalive = Task.Delay(TimeSpan.FromSeconds(25), heartbeat.Token);
                if (await Task.WhenAny(available, keepalive) == available)
                {
                    await heartbeat.CancelAsync();
                    if (!await available) return;
                    while (subscription.Events.TryRead(out var frame)) await SendAsync("frame", frame);
                    available = subscription.Events.WaitToReadAsync(deadline.Token).AsTask();
                }
                else
                {
                    await context.Response.WriteAsync(": keepalive\n\n", deadline.Token);
                    await context.Response.Body.FlushAsync(deadline.Token);
                }
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
        catch (IOException) when (subscription.FailureCode is not null)
        { await SendAsync("resync", new { reasonCode = subscription.FailureCode }); }

        async Task SendAsync(string kind, object value)
        {
            request.Require(ControlCapability.LogsRead);
            var message = JsonSerializer.Serialize(new { kind, key, data = value }, NotificationUseCases.Json);
            await context.Response.WriteAsync("data: " + message + "\n\n", deadline.Token);
            await context.Response.Body.FlushAsync(deadline.Token);
        }
    }

    private static async Task StreamArchivedAsync(HttpContext context, AuthenticatedControlRequest request, RunLogKey key,
        ExecutionLogReader reader)
    {
        var log = reader.ReadTail(key, 65536);
        var frames = log.Slices.Select((slice, index) => new LiveLogFrame(index + 1, slice.ObservedOffset, slice.Source,
            slice.FileSourceId, slice.FileOffset, slice.Bytes, false)).ToArray();
        var tail = new LiveLogTail(key, frames.Length, log.Description.ObservedBytes, log.Description.IsComplete, log.PrefixOmitted, frames);
        request.Require(ControlCapability.LogsRead);
        context.Response.ContentType = "text/event-stream";
        var message = JsonSerializer.Serialize(new { kind = "tail", key, data = tail }, NotificationUseCases.Json);
        await context.Response.WriteAsync("data: " + message + "\n\n", context.RequestAborted);
    }

    private static async Task StreamSimulationAsync(HttpContext context, AuthenticatedControlRequest request, RunLogKey key,
        DebugRunningLog log, Task retired)
    {
        context.Response.ContentType = "text/event-stream";
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        long sequence = 1;
        long offset = 0;
        try
        {
            var first = Frame()!;
            await SendAsync("tail", new LiveLogTail(key, first.Sequence, offset, false, false, [first]));
            while (!retired.IsCompleted)
            {
                var tick = timer.WaitForNextTickAsync(deadline.Token).AsTask();
                if (await Task.WhenAny(tick, retired) == retired || !await tick) return;
                if (Frame() is { } frame) await SendAsync("frame", frame);
                else
                {
                    request.Require(ControlCapability.LogsRead);
                    await context.Response.WriteAsync(": keepalive\n\n", deadline.Token);
                    await context.Response.Body.FlushAsync(deadline.Token);
                }
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }

        LiveLogFrame? Frame()
        {
            var frame = log.Frame(sequence, offset);
            if (frame is null) return null;
            sequence++;
            offset += frame.Bytes.Length;
            return frame;
        }

        async Task SendAsync(string kind, object value)
        {
            request.Require(ControlCapability.LogsRead);
            var message = JsonSerializer.Serialize(new { kind, key, data = value }, NotificationUseCases.Json);
            await context.Response.WriteAsync("data: " + message + "\n\n", deadline.Token);
            await context.Response.Body.FlushAsync(deadline.Token);
        }
    }
}
