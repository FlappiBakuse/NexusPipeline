using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class CheckInSchedule
{
    [Theory(DisplayName = "An Actual Installed CheckIn Schedule Uses The Current Host Minute And Sends Only Its Explicit Saved Notification Selection Through The Real Queue")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DispatchesSavedSelection(bool notify)
    {
        var inputs = new FastPluginInputs("game-checkin");
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        var clock = new CheckInClock();
        await using var fixture = new CheckInFixture(inputs, clock);
        var selected = await fixture.SaveNotification(sink.Address); _ = await fixture.SaveNotification(sink.Address);
        await fixture.OpenAsync(); var editor = await fixture.Call("open-editor", new { taskId = (Guid?)null, expectedRevision = 0 });
        var secret = new Dictionary<string, object>();
        foreach (var field in Credentials.Keys) secret[field] = field == "kuro" ?
            new { action = "set", fieldGeneration = 0, value = Credentials[field] } : new { action = "keep", fieldGeneration = 0 };
        var state = await fixture.Call("save-task", new { editorSessionId = editor.GetProperty("editorSessionId").GetString(), secrets = secret, draft = new {
            id = (Guid?)null, name = "scheduled", remark = "", enabled = true, games = new { kuro = new[] { "ww" } },
            schedules = new[] { new { id = Guid.NewGuid(), days = new[] { 0, 1, 2, 3, 4, 5, 6 }, enabled = true,
                time = clock.GetLocalNow().ToString("HH:mm", CultureInfo.InvariantCulture) } },
            notification = new { enabled = notify, notificationTaskIds = notify ? new[] { selected.ToString("D") } : Array.Empty<string>() } } });
        var task = Assert.Single(state.GetProperty("tasks").EnumerateArray()).GetProperty("id").GetGuid();
        fixture.Schedules.Start(); var completed = await fixture.CompletedSchedule(task); await fixture.Schedules.StopAsync();
        Assert.Equal("succeeded", completed.Result!.Returned!.Business.ToString().ToLowerInvariant());
        Assert.Equal(1, fixture.Http.Submissions); Assert.Empty(sink.Requests);
        Assert.Equal(notify ? 1 : 0, fixture.Execution.Count("notification_deliveries"));
        Assert.Equal(0, fixture.Execution.Count("plugin_work_runs WHERE kind='manual'"));
        await fixture.Notifications.RunPassAsync(default);
        Assert.Equal(notify ? 1 : 0, sink.Requests.Count); Assert.Null(fixture.Notifications.FailureCode);
        var current = await fixture.Call("read-state", new { }, read: true);
        var run = Assert.Single(current.GetProperty("tasks").EnumerateArray()).GetProperty("recentRun");
        Assert.Equal("scheduled", run.GetProperty("trigger").GetString());
        Assert.Equal("success", run.GetProperty("status").GetString());
        Assert.Equal("success", Assert.Single(run.GetProperty("results").EnumerateArray()).GetProperty("code").GetString());
        _ = PluginWorkRuns.ScheduledRuns(fixture.Catalog.Database, pendingOnly: false);
        inputs.VerifyUnchanged();
    }

    private sealed class CheckInClock : TimeProvider
    {
        private readonly DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
    }

    private static readonly IReadOnlyDictionary<string, string> Credentials = new Dictionary<string, string>
    {
        ["cn"] = "cookie_token_v2=synthetic-cn-token; account_id_v2=123456",
        ["os"] = "ltoken_v2=synthetic-os-token; ltuid_v2=123456",
        ["skland"] = "synthetic-skland-token", ["skport"] = "synthetic-skport-token", ["kuro"] = "synthetic-private-token",
        ["tajiduo"] = JsonSerializer.Serialize(new { accessToken = "synthetic-access", refreshToken = "synthetic-refresh", uid = "123456",
            deviceId = "synthetic-device", roleId = "789123", sdkToken = "synthetic-sdk-token", sdkUid = "456789" })
    };
}
