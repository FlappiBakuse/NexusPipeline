using System.Net;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Host.Control.Notifications;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Automation;
using NexusPipeline.Platform.Storage.Notifications;
using NexusPipeline.Platform.Storage.Settings;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class HostRuntimeFixTests
{
    [Fact]
    public async Task ExternalNotificationEditsInvalidateOpenEditorVersions()
    {
        var id = Guid.NewGuid();
        var input = new NotificationTaskInput("fixture", "", NotificationTaskKind.Webhook, true, NotificationChannelConfiguration.Default);
        string path = "";
        await using var host = await ControlHttpFixture.StartAsync(async (instance, database, contracts, lease, index, resources) =>
        {
            path = Path.Combine(new RuntimeLayout(instance).Config, NotificationConfigDocument.FileName);
            var service = new NotificationCatalogService(instance, database, lease, resources, index, contracts);
            _ = await service.SaveAsync(Guid.NewGuid(), "fixture", 0, id, 0, input, []);
        });
        var opened = await ReadCatalog();
        var oldTask = Assert.Single(opened.Tasks);
        var live = JsonSerializer.Deserialize<NotificationConfigDocument>(File.ReadAllBytes(path), RuntimeConfigStore.Json)!;
        var channel = Assert.Single(live.Channels);
        var changed = live with
        {
            Tasks = [Assert.Single(live.Tasks) with { IsEnabled = false }],
            Channels = [channel with { Configuration = channel.Configuration with { TimeoutSeconds = 42 } }]
        };
        var edited = RuntimeConfigStore.Encode(changed);
        File.WriteAllBytes(path, edited);

        using var rejected = await Save(opened.Revision, oldTask.Revision, input with { Remark = "edited in old page" });
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        using (var error = JsonDocument.Parse(await rejected.Content.ReadAsByteArrayAsync()))
            Assert.Equal("revision_conflict", error.RootElement.GetProperty("code").GetString());
        Assert.Equal(edited, File.ReadAllBytes(path));
        var refreshed = await ReadCatalog();
        var current = Assert.Single(refreshed.Tasks);
        Assert.NotEqual(opened.Revision, refreshed.Revision);
        Assert.NotEqual(oldTask.Revision, current.Revision);
        Assert.False(current.IsEnabled);
        Assert.Equal(42, current.Configuration.TimeoutSeconds);

        using var accepted = await Save(refreshed.Revision, current.Revision,
            input with { IsEnabled = current.IsEnabled, Configuration = current.Configuration, Remark = "saved after refresh" });
        accepted.EnsureSuccessStatusCode();
        var saved = await ReadCatalog();
        Assert.Equal(refreshed.Revision + 1, saved.Revision);
        Assert.Equal(current.Revision + 1, Assert.Single(saved.Tasks).Revision);

        async Task<NotificationTaskCatalog> ReadCatalog() =>
            (await host.Client.GetFromJsonAsync<NotificationTaskCatalog>("control/v1/notifications", NotificationUseCases.Json))!;

        Task<HttpResponseMessage> Save(long catalogRevision, long taskRevision, NotificationTaskInput value) =>
            host.Client.PostAsJsonAsync("control/v1/notifications/save", new
            {
                format = "nexus.control.notification-command", version = 1, action = "save", operationId = Guid.NewGuid(),
                expectedCatalogRevision = catalogRevision, taskId = id, expectedTaskRevision = taskRevision, input = value
            }, NotificationUseCases.Json);
    }

    [Fact]
    public async Task ReadsOnlyDeclaredGenericExecutableIcons()
    {
        var iconId = Guid.NewGuid();
        var plainId = Guid.NewGuid();
        var missingId = Guid.NewGuid();
        var specializedId = Guid.NewGuid();
        await using var host = await ControlHttpFixture.StartAsync((instance, database, _, _, _, _) =>
        {
            var directory = Path.Combine(Path.GetDirectoryName(instance.RuntimeRoot)!, "script");
            Directory.CreateDirectory(directory);
            var hostExecutable = Environment.GetEnvironmentVariable("NEXUS_TEST_HOST_EXE")!;
            File.Copy(hostExecutable, Path.Combine(directory, "with-icon.exe"));
            File.Copy(Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE")!, Path.Combine(directory, "plain.exe"));
            var root = new AutomationRoot(Guid.NewGuid(), 0, "Scripts", AutomationRootKind.Script, directory);
            var scripts = new[]
            {
                Script(iconId, "with-icon.exe"), Script(plainId, "plain.exe"), Script(missingId, "missing.exe"),
                Script(specializedId, "with-icon.exe") with { Name = "Specialized", Kind = AutomationKind.Specialized, ExtensionId = "fixture-plugin" }
            };
            var changes = new AutomationChanges(0, [root], [.. scripts], [], [], [], [], []);
            new AutomationDefinitionStore(database).Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "fixture", changes),
                changes, DateTimeOffset.UtcNow);
            return Task.CompletedTask;

            AutomationScript Script(Guid id, string executable) => new(id, 0, executable, AutomationKind.Generic, root.Id,
                null, new(root.Id, executable), [], [], [], new(1, 0, 0), new(AutomationJudgementLanguage.Keywords, [], [], null));
        });

        using var icon = await host.Client.GetAsync(Route(iconId));
        Assert.Equal(HttpStatusCode.OK, icon.StatusCode);
        Assert.Equal("image/png", icon.Content.Headers.ContentType?.MediaType);
        Assert.True(icon.Headers.CacheControl?.NoStore);
        Assert.Equal("nosniff", Assert.Single(icon.Headers.GetValues("X-Content-Type-Options")));
        var bytes = await icon.Content.ReadAsByteArrayAsync();
        Assert.InRange(bytes.Length, 8, 256 * 1024);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, bytes[..8]);

        foreach (var id in new[] { plainId, missingId })
        {
            using var unavailable = await host.Client.GetAsync(Route(id));
            Assert.Equal(HttpStatusCode.NoContent, unavailable.StatusCode);
        }
        foreach (var id in new[] { specializedId, Guid.NewGuid() })
        {
            using var unknown = await host.Client.GetAsync(Route(id));
            Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        }
        using var badId = await host.Client.GetAsync("control/v1/automation/scripts/not-a-guid/icon");
        Assert.Equal(HttpStatusCode.NotFound, badId.StatusCode);
        using var arbitraryPath = await host.Client.GetAsync(Route(iconId) + "?path=plain.exe");
        Assert.Equal(HttpStatusCode.BadRequest, arbitraryPath.StatusCode);
        using var foreignOrigin = new HttpRequestMessage(HttpMethod.Get, Route(iconId));
        foreignOrigin.Headers.Add("Origin", "https://fixture.invalid");
        using var rejected = await host.Client.SendAsync(foreignOrigin);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);

        static string Route(Guid id) => $"control/v1/automation/scripts/{id:D}/icon";
    }
}
