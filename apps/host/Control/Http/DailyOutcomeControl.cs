using System.Runtime.Versioning;
using NexusPipeline.Core.Control;
using NexusPipeline.Host.Control.Notifications;
using NexusPipeline.Platform.Records;

namespace NexusPipeline.Host.Control.Http;

[SupportedOSPlatform("windows")]
internal sealed class DailyOutcomeControl(ControlAuthentication authority, DailyOutcomeReader reader,
    Func<IEnumerable<Guid>> scripts, Func<IEnumerable<Guid>> tasks)
{
    private const int MaximumIds = 100;

    internal void Map(WebApplication app)
    {
        app.MapGet("/control/v1/records/summary/scripts/days", (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.RecordsRead);
            var summary = reader.ReadScripts(Ids(context, "scriptIds") ?? scripts());
            request.Require(ControlCapability.RecordsRead);
            return Results.Json(new
            {
                summary.TimeZone,
                summary.Dates,
                Items = summary.Items.Select(item => new { ScriptId = item.Id, item.Succeeded, item.Failed })
            }, NotificationUseCases.Json);
        });
        app.MapGet("/control/v1/notifications/summary/days", (HttpContext context) =>
        {
            var request = authority.Require(context, ControlCapability.NotificationsRead);
            var summary = reader.ReadNotifications(Ids(context, "taskIds") ?? tasks());
            request.Require(ControlCapability.NotificationsRead);
            return Results.Json(new
            {
                summary.TimeZone,
                summary.Dates,
                Items = summary.Items.Select(item => new { TaskId = item.Id, item.Succeeded, item.Failed })
            }, NotificationUseCases.Json);
        });
    }

    private static Guid[]? Ids(HttpContext context, string key)
    {
        var query = context.Request.Query;
        if (query.Count == 0) return null;
        if (query.Count != 1 || !StringComparer.Ordinal.Equals(query.Single().Key, key) ||
            !query.TryGetValue(key, out var values) || values.Count is < 1 or > MaximumIds)
            throw new ControlRequestException(400, "query_invalid");
        return values.Select(value => ControlQueryValues.Id(value ?? "")).ToArray();
    }
}
