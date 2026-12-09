using System.Diagnostics;
using System.Net;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Control;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Host.Control.Mcp;
using NexusPipeline.Host.Control.Records;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Core.Records;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Security;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class RuntimeStorageTests
{
    [Fact]
    public async Task ColdStartsAndRepairsThroughTheHost()
    {
        var root = OwnedRoot();
        await WithHost(root, async address =>
        {
            using var client = new HttpClient();
            using var response = await client.GetAsync(new Uri(address, "/control/v1/status"));
            response.EnsureSuccessStatusCode();
        });
        var instance = new InstanceRoot(new()).OpenExisting(root);
        var layout = new RuntimeLayout(instance);
        using (var identity = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(root, "instance.json"))))
            Assert.Equal(RuntimeLayout.DataFormatVersion, identity.RootElement.GetProperty("dataFormatVersion").GetInt32());
        Assert.Equal(RuntimeConfigStore.Names.Order(), Directory.GetFiles(layout.Config, "*.json")
            .Select(Path.GetFileName).Where(name => !name!.StartsWith('.')).Order());
        Assert.True(File.Exists(layout.Database));
        Assert.False(Directory.Exists(Path.Combine(root, "domain-state")));
        Assert.False(Directory.Exists(Path.Combine(root, "journals")));
        Assert.False(Directory.Exists(Path.Combine(root, "blobs")));
        Assert.All(Directory.EnumerateFileSystemEntries(layout.State), path =>
            Assert.Contains(Path.GetFileName(path), new[] { "nexus.db", "nexus.db-wal", "nexus.db-shm" }));
        using (var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true))
            Assert.Equal("wal", DatabaseConnections.Scalar(connection, "PRAGMA journal_mode;"));
        foreach (var name in new[] { "judgements", "profiles", "logs/host", "logs/runs", "screenshots", "plugins", "backups" })
            Assert.True(Directory.Exists(Path.Combine(layout.Data, name)));

        var ordinary = Path.Combine(layout.Config, "accounts.json");
        var settings = Path.Combine(layout.Config, "settings.json");
        File.WriteAllBytes(settings, RuntimeDocumentFile.Encode(HostSettings.Default with
            { Service = HostSettings.Default.Service with { AllowRemoteAccess = true } }));
        await WithHost(root, async ready =>
        {
            Assert.Equal(IPAddress.Any, Assert.Single(IPGlobalListeners(ready.Port)).Address);
            using var client = new HttpClient { BaseAddress = ready };
            var notifications = Path.Combine(layout.Config, "notifications.json");
            var original = File.ReadAllBytes(notifications);
            File.WriteAllText(notifications, "[");
            using (var invalidStatus = JsonDocument.Parse(await client.GetStringAsync("/control/v1/status")))
            {
                var storage = invalidStatus.RootElement.GetProperty("storage");
                Assert.False(storage.GetProperty("automaticNotifications").GetBoolean());
                Assert.True(storage.GetProperty("automaticScheduling").GetBoolean());
                Assert.Contains(storage.GetProperty("diagnostics").EnumerateArray(), item =>
                    item.GetProperty("fileName").GetString() == "notifications.json");
            }
            File.WriteAllBytes(notifications, original);
            using var repaired = JsonDocument.Parse(await client.GetStringAsync("/control/v1/status"));
            Assert.True(repaired.RootElement.GetProperty("storage").GetProperty("automaticNotifications").GetBoolean());
        });
        byte[] invalid = "[\n  ,\n]\n"u8.ToArray();
        File.WriteAllBytes(ordinary, invalid);
        File.WriteAllBytes(settings, invalid);
        await WithHost(root, async ready =>
        {
            var endpoint = Assert.Single(IPGlobalListeners(ready.Port));
            Assert.Equal(IPAddress.Loopback, endpoint.Address);
            using var client = new HttpClient { BaseAddress = ready };
            using var status = JsonDocument.Parse(await client.GetStringAsync("/control/v1/status"));
            var store = status.RootElement.GetProperty("storage");
            Assert.Equal("repair", store.GetProperty("mode").GetString());
            Assert.False(store.GetProperty("automaticScheduling").GetBoolean());
            Assert.False(store.GetProperty("automaticNotifications").GetBoolean());
            foreach (var name in new[] { "accounts.json", "settings.json" })
                Assert.Contains(store.GetProperty("diagnostics").EnumerateArray(), item =>
                    item.GetProperty("fileName").GetString() == name && item.GetProperty("line").GetInt64() == 2);
            Assert.True((await client.GetAsync("/control/v1/doctor")).IsSuccessStatusCode);
            Assert.True((await client.GetAsync("/control/v1/runtime/storage")).IsSuccessStatusCode);
            Assert.Equal(invalid, File.ReadAllBytes(ordinary));
            Assert.Equal(invalid, File.ReadAllBytes(settings));
        });
    }

    private static void AssertTail(JsonElement response, string expected)
    {
        Assert.True(response.GetProperty("prefixOmitted").GetBoolean());
        var slice = Assert.Single(response.GetProperty("slices").EnumerateArray());
        Assert.Equal(expected, System.Text.Encoding.UTF8.GetString(slice.GetProperty("bytes").GetBytesFromBase64()));
    }

    private static object? Scalar(SqliteConnection connection, string pragma)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA " + pragma + ";";
        return command.ExecuteScalar();
    }

    private static System.Net.IPEndPoint[] IPGlobalListeners(int port) => System.Net.NetworkInformation.IPGlobalProperties
        .GetIPGlobalProperties().GetActiveTcpListeners().Where(item => item.Port == port).ToArray();

    private static string OwnedRoot() => Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!,
        "runtime-storage-" + Guid.NewGuid().ToString("N"), "runtime");

    internal static async Task WithHost(string root, Func<Uri, Task> test)
    {
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("NEXUS_TEST_HOST_EXE")!)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        foreach (var value in new[] { "serve", "--runtime-root", root, "--port", "0" }) start.ArgumentList.Add(value);
        using var host = Process.Start(start) ?? throw new IOException("fixture_host_missing");
        var errors = ReadDiagnosticTailAsync(host.StandardError);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        {
            while (await host.StandardOutput.ReadLineAsync(limit.Token) is { } line)
            {
                if (!line.StartsWith('{')) continue;
                using var frame = JsonDocument.Parse(line);
                if (!frame.RootElement.TryGetProperty("kind", out var kind) || kind.GetString() != "host.ready") continue;
                await test(new Uri(frame.RootElement.GetProperty("address").GetString()!));
                return;
            }
            throw new IOException("fixture_host_not_ready: " + await errors.WaitAsync(limit.Token));
        }
        catch (Exception error) when (host.HasExited)
        {
            throw new IOException("fixture_host_exited: " + await errors.WaitAsync(TimeSpan.FromSeconds(10)), error);
        }
        finally
        {
            if (!host.HasExited) host.Kill(entireProcessTree: true);
            await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await errors.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static async Task<string> ReadDiagnosticTailAsync(StreamReader reader)
    {
        const int capacity = 4096;
        var tail = new char[capacity];
        var chunk = new char[capacity];
        var length = 0;
        while (await reader.ReadAsync(chunk.AsMemory()) is var count && count > 0)
        {
            var keep = Math.Min(length, capacity - count);
            tail.AsSpan(length - keep, keep).CopyTo(tail);
            chunk.AsSpan(0, count).CopyTo(tail.AsSpan(keep));
            length = keep + count;
        }
        return new(tail, 0, length);
    }
}
