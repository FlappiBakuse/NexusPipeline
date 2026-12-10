using System.Net;
using System.Text.Json;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

public sealed partial class DebugModeTests
{
    [Fact]
    public async Task DiscoversAndRegistersEmulatorsWithinTheCurrentSimulationGeneration()
    {
        var instance = NewInstance();
        _ = Enable(instance);
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = ExecutionClient(address);
            var pid = await ExecutionHostPid(client);
            using var original = await Json(client, "/control/v1/automation");
            await Switch(client, instance, pid, "light");
            var light = await CheckDiscovery(client, 2, register: true);
            await Switch(client, instance, pid, "heavy");
            var heavy = await CheckDiscovery(client, 1, register: false);
            Assert.Empty(heavy.Intersect(light));

            await Switch(client, instance, pid, "empty");
            using (var empty = await DiscoverEmulators(client, null))
            {
                Assert.Equal("unavailable", empty.RootElement.GetProperty("state").GetString());
                Assert.All(empty.RootElement.GetProperty("vendors").EnumerateArray(), item =>
                    Assert.Empty(item.GetProperty("instances").EnumerateArray()));
            }
            using (var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true))
                Assert.Equal(56L, DatabaseConnections.Scalar(connection, "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name NOT LIKE 'sqlite_%';"));

            await Switch(client, instance, pid, "off");
            using var restored = await Json(client, "/control/v1/automation");
            Assert.Equal(original.RootElement.GetProperty("catalogRevision").GetInt64(), restored.RootElement.GetProperty("catalogRevision").GetInt64());
            foreach (var name in new[] { "emulatorGroups", "emulatorInstances" })
                Assert.Equal(original.RootElement.GetProperty("bundle").GetProperty(name).GetRawText(),
                    restored.RootElement.GetProperty("bundle").GetProperty(name).GetRawText());
        });
    }

    private static async Task<string[]> CheckDiscovery(HttpClient client, int newInstances, bool register)
    {
        using var automation = await Json(client, "/control/v1/automation");
        var revision = automation.RootElement.GetProperty("catalogRevision").GetInt64();
        var registered = EmulatorTargetIds(automation);
        using var discovery = await DiscoverEmulators(client, revision);
        var groups = discovery.RootElement.GetProperty("vendors").EnumerateArray().ToDictionary(item => item.GetProperty("vendor").GetString()!);
        Assert.Equal("partial", discovery.RootElement.GetProperty("state").GetString());
        Assert.Equal(revision, discovery.RootElement.GetProperty("catalogRevision").GetInt64());
        Assert.Contains(Statuses("mumu"), item => item == "online");
        Assert.Contains(Statuses("mumu"), item => item == "stopped");
        Assert.All(Statuses("ldplayer"), item => Assert.Equal("online", item));
        Assert.All(Statuses("bluestacks"), item => Assert.Equal("stopped", item));
        Assert.NotEmpty(Statuses("adb"));
        Assert.Single(groups.Values.SelectMany(group => group.GetProperty("diagnostics").EnumerateArray()));

        var candidates = groups.Where(group => group.Key != "adb").SelectMany(group => group.Value.GetProperty("instances").EnumerateArray())
            .Select(item => new { vendor = item.GetProperty("vendor"), displayName = item.GetProperty("displayName"), identification = item.GetProperty("identification") }).ToArray();
        var ids = candidates.Select(item => item.identification.GetProperty("targetId").GetString()!).Except(registered).ToArray();
        Assert.Equal(newInstances, ids.Length);
        if (!register) return ids;

        using (await PostPlugin(client, "/control/v1/automation/change", new
        {
            format = "nexus.control.automation-change", version = 1, operationId = Guid.NewGuid(),
            expectedCatalogRevision = revision, mergeEmulators = candidates,
            roots = Array.Empty<object>(), scripts = Array.Empty<object>(), users = Array.Empty<object>(), bindings = Array.Empty<object>(),
            queues = Array.Empty<object>(), schedules = Array.Empty<object>(), removed = Array.Empty<object>()
        })) { }
        await AssertPluginError(client, "/control/v1/automation/emulators/discover", EmulatorDiscoveryCommand(revision),
            HttpStatusCode.Conflict, "revision_conflict");
        using var updated = await Json(client, "/control/v1/automation");
        Assert.Empty(ids.Except(EmulatorTargetIds(updated)));
        using var rescanned = await DiscoverEmulators(client, updated.RootElement.GetProperty("catalogRevision").GetInt64());
        var found = rescanned.RootElement.GetProperty("vendors").EnumerateArray()
            .SelectMany(group => group.GetProperty("instances").EnumerateArray())
            .Where(item => item.GetProperty("vendor").GetString() != "adb")
            .Select(item => item.GetProperty("identification").GetProperty("targetId").GetString()!);
        Assert.Empty(found.Except(EmulatorTargetIds(updated)));
        return ids;

        string?[] Statuses(string vendor) => groups[vendor].GetProperty("instances").EnumerateArray()
            .Select(item => item.GetProperty("status").GetString()).ToArray();
    }

    private static IEnumerable<string> EmulatorTargetIds(JsonDocument automation) => automation.RootElement
        .GetProperty("bundle").GetProperty("emulatorInstances").EnumerateArray().Select(item => item.GetProperty("identification"))
        .Where(item => item.TryGetProperty("targetId", out var id) && id.ValueKind == JsonValueKind.String)
        .Select(item => item.GetProperty("targetId").GetString()!);

    private static object EmulatorDiscoveryCommand(long? revision) => new
    { format = "nexus.control.emulator-discover", version = 1, expectedCatalogRevision = revision };

    private static Task<JsonDocument> DiscoverEmulators(HttpClient client, long? revision) =>
        PostPlugin(client, "/control/v1/automation/emulators/discover", EmulatorDiscoveryCommand(revision));
}
