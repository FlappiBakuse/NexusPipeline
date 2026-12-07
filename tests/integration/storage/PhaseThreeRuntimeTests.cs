using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class PhaseThreeRuntimeTests(ITestOutputHelper output)
{
    [Fact]
    public async Task PersistsAutomationNotificationAndWatermarkAcrossHostRestart()
    {
        const string testRoute = "/control/v1/notifications/test";
        var folder = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "phase-three-" + Guid.NewGuid().ToString("N"));
        var runtime = Path.Combine(folder, "runtime");
        var application = Path.Combine(folder, "host");
        Directory.CreateDirectory(folder);
        MaintenanceBinaryFixture.CopyBuild(application);
        output.WriteLine(folder);
        var executable = Path.Combine(application, "NexusPipeline.exe");
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        var task = Guid.NewGuid();
        var test = Guid.NewGuid();
        var seed = AutomationDefinitionSeed.Create(folder);
        var account = seed.Users[0];
        var queue = seed.Queues[0];
        var schedule = seed.Schedules[0];
        long minute = 0;

        await Launch(async (client, cancellation) =>
        {
            var due = DateTimeOffset.UtcNow.AddMinutes(1);
            minute = due.ToUnixTimeSeconds() / 60;
            var changes = seed with
            {
                Schedules = [schedule with { IsEnabled = true, LocalMinute = due.Hour * 60 + due.Minute, Weekdays = [(int)due.DayOfWeek] }]
            };
            var catalog = AutomationEdits.Apply(AutomationCatalog.Empty, changes);
            using var bundle = JsonDocument.Parse(new AutomationBundleCodec(new()).Encode(catalog, DateTimeOffset.UtcNow, null, null));
            var root = changes.Roots[0];
            await Post(client, "/control/v1/automation/change", new
            {
                format = "nexus.control.automation-change", version = 1, operationId = Guid.NewGuid(), expectedCatalogRevision = 0,
                roots = new[] { new { root.Id, expectedRevision = 0, root.Name, kind = "script", root.Path } },
                scripts = ChangeRows(bundle.RootElement, "scripts"), users = ChangeRows(bundle.RootElement, "users"),
                bindings = ChangeRows(bundle.RootElement, "bindings"), queues = ChangeRows(bundle.RootElement, "queues"),
                schedules = ChangeRows(bundle.RootElement, "schedules"), removed = Array.Empty<object>()
            }, cancellation);
            var input = new NotificationTaskInput("Restart webhook", "", NotificationTaskKind.Webhook, false,
                NotificationChannelConfiguration.Default with { WebhookKind = NotificationWebhookKind.Generic, WebhookTemplate = "{\"text\":{text}}" });
            await Post(client, "/control/v1/notifications/save", new
            {
                format = "nexus.control.notification-command", version = 1, action = "save", operationId = Guid.NewGuid(),
                expectedCatalogRevision = 0, taskId = task, expectedTaskRevision = 0, input,
                secrets = new[] { new { field = "webhook-url", expectedRevision = 0, disposition = "set", value = sink.Address.AbsoluteUri } }
            }, cancellation);
            await Post(client, testRoute, new
            {
                format = "nexus.control.notification-command", version = 1, action = "test", operationId = test,
                expectedCatalogRevision = 1, taskId = task, expectedTaskRevision = 1
            }, cancellation);

            var instance = new InstanceRoot(new()).OpenExisting(runtime);
            using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
            using var watermark = DatabaseConnections.Command(connection, null,
                "SELECT utc_minute FROM schedule_state WHERE revision IS NOT NULL ORDER BY revision DESC LIMIT 1;");
            while (!Equals(watermark.ExecuteScalar(), minute) || !await TestSucceeded(client, testRoute, test, cancellation))
                await Task.Delay(150, cancellation);
        });

        await Launch(async (client, cancellation) =>
        {
            using var read = JsonDocument.Parse(await client.GetStringAsync("/control/v1/automation", cancellation));
            Assert.Equal(1, read.RootElement.GetProperty("catalogRevision").GetInt64());
            Assert.Contains(read.RootElement.GetProperty("bundle").GetProperty("users").EnumerateArray(), item => item.GetProperty("id").GetGuid() == account.Id);
            Assert.Contains(read.RootElement.GetProperty("bundle").GetProperty("queues").EnumerateArray(), item => item.GetProperty("id").GetGuid() == queue.Id);
            Assert.True(await TestSucceeded(client, testRoute, test, cancellation));
            using var connection = NexusStateDatabase.OpenCurrent(new InstanceRoot(new()).OpenExisting(runtime), readOnly: true);
            using var watermark = DatabaseConnections.Command(connection, null,
                "SELECT utc_minute FROM schedule_state WHERE revision IS NOT NULL ORDER BY revision DESC LIMIT 1;");
            Assert.Equal(minute, watermark.ExecuteScalar());
            using var deliveries = DatabaseConnections.Command(connection, null,
                "SELECT status,attempts,last_error FROM notification_deliveries WHERE source_operation_id=$0;", test.ToString("D"));
            using var delivery = deliveries.ExecuteReader();
            Assert.True(delivery.Read());
            Assert.Equal("Succeeded", delivery.GetString(0));
            Assert.Equal(1, delivery.GetInt32(1));
            Assert.True(delivery.IsDBNull(2));
            Assert.False(delivery.Read());
            Assert.Single(sink.Requests);
        });
        Assert.DoesNotContain("exception", await File.ReadAllTextAsync(Path.Combine(folder, "host.stderr.log")), StringComparison.OrdinalIgnoreCase);

        async Task Launch(Func<HttpClient, CancellationToken, Task> check)
        {
            using var console = new ConsoleHostFixture(executable, runtime, 0, separateGroup: true);
            using var host = console.Process;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(95));
            try
            {
                var line = await console.Output.ReadLineAsync(timeout.Token);
                Assert.False(string.IsNullOrWhiteSpace(line), host.HasExited ? await console.Errors : null);
                using var ready = JsonDocument.Parse(line!);
                Assert.Equal("host.ready", ready.RootElement.GetProperty("kind").GetString());
                using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
                    { BaseAddress = new(ready.RootElement.GetProperty("address").GetString()!) };
                await check(client, timeout.Token);
                console.InterruptGroup();
                await host.WaitForExitAsync(timeout.Token);
                Assert.Equal(0, host.ExitCode);
            }
            finally
            {
                if (!host.HasExited) host.Kill(entireProcessTree: true);
                await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                await File.AppendAllTextAsync(Path.Combine(folder, "host.stderr.log"), await console.Errors);
            }
        }
    }

    private static object[] ChangeRows(JsonElement bundle, string field) =>
        bundle.GetProperty(field).EnumerateArray().Select(value => (object)new { expectedRevision = 0, value }).ToArray();

    private static async Task Post(HttpClient client, string route, object document, CancellationToken cancellation)
    {
        using var response = await client.PostAsJsonAsync(route, document, RuntimeDocumentFile.Json, cancellation);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(cancellation));
    }

    private static async Task<bool> TestSucceeded(HttpClient client, string route, Guid test, CancellationToken cancellation)
    {
        using var read = JsonDocument.Parse(await client.GetStringAsync($"{route}/{test:D}", cancellation));
        return read.RootElement.GetProperty("state").GetString() == "succeeded";
    }
}
