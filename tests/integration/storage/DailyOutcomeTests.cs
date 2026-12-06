using System.Globalization;
using System.Net;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Settings;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class DailyOutcomeTests
{
    private const string ScriptRoute = "/control/v1/records/summary/scripts/days";
    private const string TaskRoute = "/control/v1/notifications/summary/days";
    private static readonly DateTimeOffset TodayStart = new(2026, 3, 8, 5, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset TomorrowStart = new(2026, 3, 9, 4, 0, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
    private static readonly string Digest = new('a', 64);

    [Fact]
    public void ProjectsFinalScriptOutcomesAcrossAccountsAndRetries()
    {
        var (database, _) = RecordStoreFixture.NewStore();
        var script = Guid.NewGuid();
        var other = Guid.NewGuid();
        var skipped = Guid.NewGuid();
        var empty = Guid.NewGuid();
        var account = Guid.NewGuid();
        var binding = Guid.NewGuid();
        IndexRun(database, 1, script, TodayStart.AddTicks(-1), [[Step("direct", script, BusinessOutcome.Succeeded)]]);
        IndexRun(database, 2, Guid.NewGuid(), TodayStart,
            [[Step("a", script, BusinessOutcome.Failed, account, binding), Step("b", other, BusinessOutcome.Succeeded)],
             [Step("a", script, BusinessOutcome.Succeeded, account, binding), Step("b", other, null), Step("skip", skipped, null)]]);
        IndexRun(database, 3, Guid.NewGuid(), TomorrowStart.AddTicks(-1),
            [[Step("one", script, BusinessOutcome.Succeeded), Step("two", script, BusinessOutcome.Failed, account, binding)]]);
        IndexRun(database, 4, script, TodayStart, [[Step("partial", script, BusinessOutcome.Partial)]]);
        IndexRun(database, 5, script, TodayStart, [[Step("cancelled", script, BusinessOutcome.Cancelled)]]);
        IndexRun(database, 6, script, TodayStart, [[Step("unverified", script, BusinessOutcome.Unverified)]]);
        IndexRun(database, 7, script, TodayStart, [[Step("retired", script, BusinessOutcome.Succeeded)]], retired: true);
        IndexRun(database, 8, script, TomorrowStart, [[Step("tomorrow", script, BusinessOutcome.Failed)]]);
        IndexRun(database, 9, script, TodayStart.AddDays(-14).AddTicks(-1), [[Step("too-old", script, BusinessOutcome.Succeeded)]]);
        IndexRun(database, 10, script, TodayStart,
            [[Step("one", script, BusinessOutcome.Succeeded), Step("two", script, BusinessOutcome.Partial, account, binding)]]);
        IndexRun(database, 11, script, TodayStart, [[Step("skipped", script, BusinessOutcome.Failed) with { Phase = "skipped" }]]);

        var result = Reader(database).ReadScripts([script, other, skipped, empty]);
        Assert.Equal(Zone.Id, result.TimeZone);
        Assert.Equal(new DateOnly(2026, 2, 22), result.Dates[0]);
        Assert.Equal(new DateOnly(2026, 3, 8), result.Dates[^1]);
        Assert.Equal(new long[] { 1, 1 }, result.Items[0].Succeeded[^2..]);
        Assert.Equal(new long[] { 0, 1 }, result.Items[0].Failed[^2..]);
        Assert.All(result.Items[0].Succeeded[..^2], count => Assert.Equal(0, count));
        Assert.All(result.Items[0].Failed[..^2], count => Assert.Equal(0, count));
        Assert.Equal(1, result.Items[1].Succeeded[^1]);
        Assert.Equal(1, result.Items[1].Succeeded.Sum());
        Assert.All(result.Items[1..], item => Assert.All(item.Failed, count => Assert.Equal(0, count)));
        Assert.All(result.Items[2..], item => Assert.All(item.Succeeded, count => Assert.Equal(0, count)));
    }

    [Fact]
    public void CountsOnlyRealTerminalNotificationDeliveries()
    {
        var (database, _) = RecordStoreFixture.NewStore();
        var task = Guid.NewGuid();
        var empty = Guid.NewGuid();
        AddDelivery(database, task, "Sent", TodayStart.AddTicks(-1));
        AddDelivery(database, task, "Sent", TodayStart);
        AddDelivery(database, task, "Failed", TomorrowStart.AddTicks(-1));
        AddDelivery(database, task, "Failed", TodayStart, savedTest: true);
        AddDelivery(database, task, "Sent", TodayStart, savedTest: true);
        AddDelivery(database, task, "Failed", TomorrowStart);
        AddDelivery(database, task, "Sent", TodayStart.AddDays(-14).AddTicks(-1));
        foreach (var state in new[] { "Pending", "Sending", "Unknown", "Skipped" })
            AddDelivery(database, task, state, TodayStart);

        var result = Reader(database).ReadNotifications([task, empty]);
        Assert.Equal(new long[] { 1, 1 }, result.Items[0].Succeeded[^2..]);
        Assert.Equal(new long[] { 0, 1 }, result.Items[0].Failed[^2..]);
        Assert.All(result.Items[0].Succeeded[..^2], count => Assert.Equal(0, count));
        Assert.All(result.Items[0].Failed[..^2], count => Assert.Equal(0, count));
        Assert.All(result.Items[1].Succeeded.Concat(result.Items[1].Failed), count => Assert.Equal(0, count));
    }

    [Fact]
    public void ReadsRangesWithTheArchiveAndTerminalIndexes()
    {
        var (database, _) = RecordStoreFixture.NewStore();
        var scripts = Plan(database, DailyOutcomeReader.ScriptsSql);
        Assert.Contains(scripts, row => row.Contains("SEARCH r USING INDEX run_records_ended (ended_at_utc_ticks>? AND ended_at_utc_ticks<?)", StringComparison.Ordinal));
        Assert.Contains(scripts, row => row.Contains("SEARCH s USING PRIMARY KEY (run_id=?)", StringComparison.Ordinal));
        var notifications = Plan(database, DailyOutcomeReader.NotificationsSql);
        Assert.Contains(notifications, row => row.Contains("SEARCH n USING COVERING INDEX notification_deliveries_terminal_summary (updated_at>? AND updated_at<?)", StringComparison.Ordinal));
        Assert.Contains(notifications, row => row.Contains("SEARCH t USING COVERING INDEX sqlite_autoindex_notification_saved_tests_", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(ScriptRoute, "scriptIds", "scriptId")]
    [InlineData(TaskRoute, "taskIds", "taskId")]
    public async Task ServesZeroFilledSeriesAndValidatesAccess(string route, string key, string idProperty)
    {
        var (database, _) = RecordStoreFixture.NewStore();
        var defaultId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        var authority = new ControlAuthentication(database.InstanceId, false, null,
            () => new(0, HostSettings.Default), null!, TimeProvider.System, null, default);
        app.Use(ControlExceptionBoundary.InvokeAsync);
        app.Use((context, next) =>
        {
            if (context.Request.Headers.ContainsKey("X-Fixture-Remote"))
                context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.10");
            return authority.InvokeAsync(context, next);
        });
        new DailyOutcomeControl(authority, Reader(database), () => [defaultId], () => [defaultId]).Map(app);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new(address) };
        await AssertSeries(route, defaultId);
        await AssertSeries($"{route}?{key}={id:D}&{key}={id:D}", id);
        using var invalid = await client.GetAsync($"{route}?{key}=invalid");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var excess = string.Join('&', Enumerable.Repeat($"{key}={id:D}", 101));
        using var tooMany = await client.GetAsync($"{route}?{excess}");
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
        using var remote = new HttpRequestMessage(HttpMethod.Get, route);
        remote.Headers.Add("X-Fixture-Remote", "1");
        using var denied = await client.SendAsync(remote);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        async Task AssertSeries(string uri, Guid expected)
        {
            using var json = JsonDocument.Parse(await client.GetStringAsync(uri));
            var summary = json.RootElement;
            Assert.Equal(Zone.Id, summary.GetProperty("timeZone").GetString());
            var dates = summary.GetProperty("dates");
            Assert.Equal(15, dates.GetArrayLength());
            Assert.Equal("2026-03-08", dates[14].GetString());
            var item = Assert.Single(summary.GetProperty("items").EnumerateArray());
            Assert.Equal(expected, item.GetProperty(idProperty).GetGuid());
            foreach (var series in new[] { "succeeded", "failed" })
                Assert.Equal(new long[15], item.GetProperty(series).Deserialize<long[]>());
        }
    }

    [Fact]
    public void UsesUtcBoundsForBothClockChanges()
    {
        var (database, _) = RecordStoreFixture.NewStore();
        var task = Guid.NewGuid();
        var fallStart = new DateTimeOffset(2026, 11, 1, 4, 0, 0, TimeSpan.Zero);
        var next = fallStart.AddHours(25);
        AddDelivery(database, task, "Sent", fallStart.AddTicks(-1));
        AddDelivery(database, task, "Sent", fallStart.AddMinutes(90));
        AddDelivery(database, task, "Sent", fallStart.AddMinutes(150));
        AddDelivery(database, task, "Failed", next.AddTicks(-1));
        AddDelivery(database, task, "Failed", next);
        var result = new DailyOutcomeReader(database, new FixedClock(next.AddTicks(-1)), Zone).ReadNotifications([task]);
        Assert.Equal(new long[] { 1, 2 }, result.Items[0].Succeeded[^2..]);
        Assert.Equal(new long[] { 0, 1 }, result.Items[0].Failed[^2..]);
    }

    private static DailyOutcomeReader Reader(NexusStateDatabase database) => new(database, new FixedClock(TomorrowStart.AddTicks(-1)), Zone);
    private sealed class FixedClock(DateTimeOffset instant) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => instant;
    }

    private static ExecutionStepView Step(string name, Guid script, BusinessOutcome? outcome, Guid? account = null, Guid? binding = null) =>
        new(name, script.ToString("D"), account?.ToString("D"), binding?.ToString("D"), [], outcome is null ? "notExecuted" : "collected", [])
        { Engine = outcome is null ? null : "Succeeded", Business = outcome?.ToString() };

    private static void IndexRun(NexusStateDatabase database, int number, Guid automation, DateTimeOffset end,
        ExecutionStepView[][] steps, bool retired = false)
    {
        var seed = RecordStoreFixture.Record(number, automation);
        var attempts = steps.Select((report, index) =>
        {
            var facts = seed.FinalAttempt with { AttemptId = Guid.NewGuid(), Ordinal = index + 1 };
            return new RunSummaryAttempt(facts, new(Guid.NewGuid(), facts.RunId, facts.AttemptId, facts.Ordinal, "committed", false, report), []);
        }).ToArray();
        var record = seed with { EndedAt = end, FinalAttempt = attempts[^1].Facts };
        var summary = new RunSummary(RunSummaryArchive.Format, 1, database.InstanceId, "fixture", end.AddSeconds(-1),
            DateOnly.FromDateTime(end.Date), record, attempts, []) { HistoryRetiredAt = retired ? end : null };
        database.Write((connection, transaction) =>
        {
            var path = $"{record.FinalAttempt.RunId:D}/run.json";
            RunSummaryArchive.Index(connection, transaction, summary, path);
            RunSummaryArchive.Index(connection, transaction, summary, path);
            return 0;
        }, false);
    }

    private static void AddDelivery(NexusStateDatabase database, Guid task, string state, DateTimeOffset timestamp, bool savedTest = false)
    {
        var operation = Guid.NewGuid();
        var testOperation = Guid.NewGuid();
        database.Accept(new(operation, "daily-fixture", Digest, "notification.delivery"), timestamp);
        if (savedTest) database.Accept(new(testOperation, "daily-fixture", Digest, "notification.test"), timestamp);
        database.Write((connection, transaction) =>
        {
            DatabaseConnections.Execute(connection, transaction, """
                INSERT INTO main.notification_deliveries(operation_id,acceptance_id,task_id,relative_path,size_bytes,sha256,document_json,state,updated_at)
                VALUES($0,$0,$1,'fixture.json',2,$2,X'7B7D',$3,$4);
                """, operation, task, operation.ToString("N") + Digest[..32], state, timestamp.ToString("O", CultureInfo.InvariantCulture));
            if (savedTest)
                DatabaseConnections.Execute(connection, transaction, "INSERT INTO main.notification_saved_tests VALUES($0,$1,'fixture.json',2,$2);",
                    testOperation, operation, Digest);
            return 0;
        }, false);
    }

    private static List<string> Plan(NexusStateDatabase database, string sql)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = DailyOutcomeReader.Query(connection, "EXPLAIN QUERY PLAN " + sql, "[]", [Guid.NewGuid()]);
        using var rows = command.ExecuteReader();
        var result = new List<string>();
        while (rows.Read()) result.Add(rows.GetString(3));
        return result;
    }
}
