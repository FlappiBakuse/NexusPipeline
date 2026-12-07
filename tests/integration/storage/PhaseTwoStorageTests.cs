using System.Diagnostics;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class PhaseTwoStorageTests
{
    private static string OwnedRoot() => Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!,
        "phase-two-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void GuardsPathComponentsAndRejectsLinks()
    {
        var root = OwnedRoot();
        var outside = root + "-outside";
        var data = Path.Combine(root, "data");
        Directory.CreateDirectory(data);
        Directory.CreateDirectory(outside);
        var link = Path.Combine(data, "link");
        var command = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"),
            $"/d /c mklink /J \"{link}\" \"{outside}\"")
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        using var junction = Process.Start(command) ?? throw new IOException("fixture_junction_not_started");
        Assert.True(junction.WaitForExit(10000));
        Assert.True(junction.ExitCode == 0, junction.StandardError.ReadToEnd());
        Assert.True((File.GetAttributes(link) & FileAttributes.ReparsePoint) != 0);
        Assert.Equal(Path.Combine(data, "item"), PathGuard.Resolve(root, "data/item"));
        Assert.Throws<IOException>(() => PathGuard.Resolve(root, Path.Combine(outside, "item")));
        Assert.Throws<IOException>(() => PathGuard.Resolve(root, "data/link/item"));
        var destination = Path.Combine(outside, "target");
        File.WriteAllText(destination, "outside");
        Assert.Throws<IOException>(() => AtomicFile.Write(root, "data/link/target", "new"u8));
        Assert.Equal("outside", File.ReadAllText(destination));
    }

    [Fact]
    public void SwapsDirectoriesAndRestoresAnInterruptedBackup()
    {
        var root = OwnedRoot();
        var target = Path.Combine(root, "payload");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "version"), "old");
        var staging = AtomicDirectorySwap.StagingPath(root, target);
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "version"), "new");
        Directory.Move(target, target + ".bak");
        AtomicDirectorySwap.Recover(root, target);
        Assert.Equal("old", File.ReadAllText(Path.Combine(target, "version")));
        AtomicDirectorySwap.Swap(root, target);
        Assert.Equal("new", File.ReadAllText(Path.Combine(target, "version")));
        Assert.False(Directory.Exists(staging));
        Assert.False(Directory.Exists(target + ".bak"));
    }

    [Fact]
    public async Task ReadsSettingsAndSameNamedSecretsAfterGracefulHostRestart()
    {
        var folder = OwnedRoot();
        var root = Path.Combine(folder, "runtime");
        Directory.CreateDirectory(folder);
        var application = Path.Combine(folder, "host");
        MaintenanceBinaryFixture.CopyBuild(application);
        var hostExecutable = Path.Combine(application, "NexusPipeline.exe");
        var subjects = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var values = new[] { "https://notification-fixture.invalid/alpha", "https://notification-fixture.invalid/beta" };
        const int savedPort = 18947;
        await RunHost(async client =>
        {
            using var settings = JsonDocument.Parse(await client.GetStringAsync("/control/v1/settings/service"));
            var preferences = settings.RootElement.GetProperty("service").Deserialize<Dictionary<string, JsonElement>>()!;
            preferences["webPort"] = JsonSerializer.SerializeToElement(savedPort);
            using var saved = await client.PostAsJsonAsync("/control/v1/settings/service", new
            {
                format = "nexus.control.service-settings", version = 1, operationId = Guid.NewGuid(),
                expectedRevision = settings.RootElement.GetProperty("revision").GetInt64(), service = preferences
            });
            Assert.True(saved.IsSuccessStatusCode, await saved.Content.ReadAsStringAsync());
            for (var index = 0; index < subjects.Length; index++)
            {
                var input = new NotificationTaskInput("Restart fixture " + index, "", NotificationTaskKind.Webhook, false,
                    NotificationChannelConfiguration.Default with { WebhookKind = NotificationWebhookKind.Generic });
                using var response = await client.PostAsJsonAsync("/control/v1/notifications/save", JsonSerializer.SerializeToElement(new
                {
                    format = "nexus.control.notification-command", version = 1, action = "save", operationId = Guid.NewGuid(),
                    expectedCatalogRevision = index, taskId = subjects[index], expectedTaskRevision = 0, input,
                    secrets = new[] { new { field = "webhook-url", expectedRevision = 0, disposition = "set", value = values[index] } }
                }, RuntimeDocumentFile.Json));
                Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
            }
        });
        await RunHost(async client =>
        {
            using var settings = JsonDocument.Parse(await client.GetStringAsync("/control/v1/settings/service"));
            Assert.Equal(savedPort, settings.RootElement.GetProperty("service").GetProperty("webPort").GetInt32());
            using var catalog = JsonDocument.Parse(await client.GetStringAsync("/control/v1/notifications"));
            Assert.Equal(2, catalog.RootElement.GetProperty("tasks").GetArrayLength());
            var instance = new InstanceRoot(new()).OpenExisting(root);
            using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
            var ids = new HashSet<Guid>();
            foreach (var (subject, expected) in subjects.Zip(values))
            {
                var key = SecretFieldKey.NotificationTask(instance.InstanceId, subject, NotificationSecretField.WebhookUrl);
                var field = SecretFieldRows.ReadField(connection, null, key);
                Assert.Equal(1, field.Revision);
                var id = Assert.IsType<Guid>(field.SecretId);
                Assert.True(ids.Add(id));
                using var value = new SecretPayloadFiles(instance, new()).Read(id, key);
                value.Use(chars => Assert.True(chars.SequenceEqual(expected)));
            }
        });

        async Task RunHost(Func<HttpClient, Task> check)
        {
            using var console = new ConsoleHostFixture(hostExecutable, root, 0, separateGroup: true);
            using var host = console.Process;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(55));
            try
            {
                var line = await console.Output.ReadLineAsync(timeout.Token);
                Assert.False(string.IsNullOrWhiteSpace(line), host.HasExited ? await console.Errors : null);
                using var ready = JsonDocument.Parse(line!);
                Assert.Equal("host.ready", ready.RootElement.GetProperty("kind").GetString());
                using var client = new HttpClient { BaseAddress = new(ready.RootElement.GetProperty("address").GetString()!) };
                await check(client);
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
}
