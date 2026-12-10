using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Core.Settings;
using NexusPipeline.Extensibility.Networking;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using Xunit;

namespace NexusPipeline.StorageTests;

public sealed partial class DebugModeTests
{
    private const string Extensions = "/control/v1/extensions";
    private const string RemoteToken = "debug-plugin-integration-bearer";

    [Fact]
    public async Task InstalledHttpPortPreservesTheOfflineBlockInEmptySimulation()
    {
        using var package = new BoundPackageFixture("data-specialized", manifest =>
            manifest["permissions"]!["networkOrigins"] = new JsonArray("https://fixture.invalid"));
        var owner = package.Catalog;
        owner.Lease.BindDebugSession(new(true, DebugProfile.Empty, 600, DebugSeedMode.Fixed, 1800, null));
        var activator = new ExtensionActivator(owner.Contracts, owner.Lease, owner.Resources, null);
        ExtensionManifest? manifest = null;
        await using var scope = await activator.ActivateSpecializedAsync(package.ManifestBytes, "fixture-plugin", (value, _, _) =>
        {
            manifest = value;
            return ValueTask.CompletedTask;
        }, default);
        var consumption = new InstalledExtensionConsumption(owner.Lease, activator, owner.Resources, scope, static () => { });
        var port = new InstalledHttpPort(consumption, scope, manifest!, DebugOfflineHttp.Create);
        var request = new ExtensionHttpRequest(new("https://fixture.invalid/"), "GET", new Dictionary<string, string>(), default, null);
        var error = await Assert.ThrowsAsync<IOException>(() => port.SendAsync(request, default).AsTask());
        Assert.Equal(DebugSessionState.Blocked, error.Message);
    }

    [Fact]
    public async Task ServesArchivedPluginDetailsWithoutOpeningTheInstalledDirectory()
    {
        RuntimeInstance instance;
        using (var fixture = new InstallRuntimeFixture(savedEnabled: false))
        {
            await fixture.InstallAsync();
            await fixture.Runtime.DisposeAsync();
            instance = fixture.Package.Catalog.Instance;
            SetPermission(instance);
        }

        var coordinator = new DebugRuntimeCoordinator(instance);
        var initial = Start(instance, coordinator);
        _ = coordinator.Request(initial, DebugProfile.Empty, 600, DebugSeedMode.Fixed, Guid.NewGuid());
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = new HttpClient { BaseAddress = address, Timeout = TimeSpan.FromSeconds(15) };
            Assert.False(Directory.Exists(Path.Combine(instance.RuntimeRoot, "extensions", "fixture-plugin")));
            const string path = Extensions + "/fixture-plugin/details";
            using var response = await client.GetAsync(path);
            var content = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, $"{path} {response.StatusCode} {content}");
            using var details = JsonDocument.Parse(content);
            Assert.Equal("fixture-plugin", details.RootElement.GetProperty("manifest").GetProperty("extensionId").GetString());
            Assert.True(details.RootElement.GetProperty("documents").TryGetProperty("README.md", out _));
        });
    }

    [Fact]
    public async Task ServesAndMutatesTheOfflinePluginCenterForEachSimulationGeneration()
    {
        var instance = NewInstance();
        _ = Enable(instance);
        await EnablePluginTestRemoteAccess(instance);
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = new HttpClient { BaseAddress = address, Timeout = TimeSpan.FromSeconds(15) };
            using var status = await Json(client, "/control/v1/status");
            var pid = status.RootElement.GetProperty("processId").GetInt32();
            await Switch(client, instance, pid, "light");
            await AssertPluginMatrix(client);
            await AssertRestrictedPluginCalls(client);
            var initialCatalog = await AssertCatalogs(client);
            var installed = await ChangePackages(client, initialCatalog);
            var preference = await AssertPluginPreferences(client);
            var approved = await ChangeLocalCandidates(client);
            await AssertMissing(client, Extensions + "/unknown-plugin/details");
            await AssertMissing(client, Extensions + "/operations/" + Guid.NewGuid());
            using (var history = await Json(client, Extensions + "/operations?limit=50"))
                Assert.Contains(history.RootElement.GetProperty("items").EnumerateArray(),
                    item => item.GetProperty("operationId").GetGuid() == preference);

            await Switch(client, instance, pid, "heavy");
            await AssertPluginMatrix(client);
            await AssertMissing(client, CatalogDetail(initialCatalog, "debug-store-install"));
            foreach (var id in new[] { installed, preference, approved })
                await AssertMissing(client, Extensions + "/operations/" + id);
            await Switch(client, instance, pid, "empty");
            using (var emptyDirectory = await Json(client, Extensions))
                Assert.True(emptyDirectory.RootElement.GetProperty("hasReleaseTrust").GetBoolean());
            using (var emptyCatalog = await client.GetAsync(Extensions + "/catalog/stable"))
                Assert.Equal(HttpStatusCode.NoContent, emptyCatalog.StatusCode);
            using (var emptyRefresh = await client.PostAsync(Extensions + "/catalog/develop/refresh", null))
                Assert.Equal(HttpStatusCode.NoContent, emptyRefresh.StatusCode);
            using (var local = await PostPlugin(client, Extensions + "/local/scan", new { }))
                Assert.Empty(local.RootElement.GetProperty("items").EnumerateArray());
            await AssertMissing(client, Extensions + "/debug-plugin-disabled/details");
            await Switch(client, instance, pid, "off");
            await AssertMissing(client, Extensions + "/debug-plugin-disabled/details");
            await AssertMissing(client, Extensions + "/operations/" + installed);
        });
    }

    private static async Task AssertPluginMatrix(HttpClient client)
    {
        using var result = await Json(client, Extensions);
        Assert.True(result.RootElement.GetProperty("hasReleaseTrust").GetBoolean());
        var expected = new (string Id, bool Enabled, bool Unofficial, string? Reason)[]
        {
            ("current", true, false, null), ("community", true, true, null), ("disabled", false, false, null),
            ("update", true, false, null), ("update-notes", false, false, null),
            ("waiting-removal", false, false, "extension_files_removed"),
            ("damaged", true, false, "extension_files_changed"),
            ("incompatible", false, false, "extension_manifest_incompatible"),
            ("host-upgrade", false, false, "extension_host_version_unsupported"),
            ("unavailable", true, false, "extension_startup_activation_failed")
        };
        var states = result.RootElement.GetProperty("items").EnumerateArray()
            .ToDictionary(item => item.GetProperty("extensionId").GetString()!);
        foreach (var (suffix, enabled, unofficial, reason) in expected)
        {
            var id = "debug-plugin-" + suffix;
            var item = states[id];
            Assert.True(item.GetProperty("isInstalled").GetBoolean());
            Assert.Equal(enabled, item.GetProperty("desiredEnabled").GetBoolean());
            Assert.Equal(unofficial, item.GetProperty("isUnofficial").GetBoolean());
            Assert.Equal(enabled && reason is null, item.GetProperty("activationId").ValueKind == JsonValueKind.String);
            Assert.False(item.GetProperty("isDevelopmentManaged").GetBoolean());
            Assert.Equal(reason, item.TryGetProperty("unavailableReason", out var unavailable) ? unavailable.GetString() : null);
            using var details = await Json(client, Extensions + "/" + id + "/details");
            Assert.Equal(id, details.RootElement.GetProperty("extensionId").GetString());
            AssertReleaseDocuments(details);
        }
        using var scan = await PostPlugin(client, Extensions + "/local/scan", new { });
        var candidates = scan.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(new[] { "awaitingVerification", "pendingApproval", "unavailable" },
            candidates.Select(item => item.GetProperty("state").GetString()).Order(StringComparer.Ordinal));
        Assert.Contains(candidates, item => item.GetProperty("reason").GetString() == "extension_local_source_unverified");
    }

    private static async Task<JsonElement> AssertCatalogs(HttpClient client)
    {
        JsonElement stable = default;
        foreach (var channel in new[] { "stable", "develop" })
        {
            var path = Extensions + "/catalog/" + channel;
            using var first = await Json(client, path);
            using var refreshed = await PostPlugin(client, path + "/refresh", null);
            var catalog = refreshed.RootElement;
            var identity = catalog.GetProperty("identity");
            Assert.Equal(channel, identity.GetProperty("channel").GetString());
            Assert.NotEqual(Guid.Empty, identity.GetProperty("generationId").GetGuid());
            Assert.Equal(2, identity.GetProperty("sequence").GetInt64());
            Assert.Matches("^[0-9a-f]{64}$", identity.GetProperty("sha256").GetString()!);
            using var cached = await Json(client, path);
            Assert.Equal(catalog.GetRawText(), cached.RootElement.GetRawText());
            await AssertMissing(client, CatalogDetail(first.RootElement, "debug-store-install"));
            await AssertMissing(client, CatalogDetail(catalog, "unknown-plugin"));
            foreach (var candidate in catalog.GetProperty("entries").EnumerateArray())
            {
                var id = candidate.GetProperty("extensionId").GetString()!;
                using var details = await Json(client, CatalogDetail(catalog, id));
                Assert.Equal(id, details.RootElement.GetProperty("manifest").GetProperty("extensionId").GetString());
                AssertReleaseDocuments(details);
            }
            if (channel == "stable") stable = catalog.Clone();
        }
        return stable;
    }

    private static async Task<Guid> ChangePackages(HttpClient client, JsonElement catalog)
    {
        const string storeId = "debug-store-install";
        using var settings = await Json(client, "/control/v1/settings");
        var settingsRevision = settings.RootElement.GetProperty("saved").GetProperty("revision").GetInt64();
        var install = Guid.NewGuid();
        var command = ApplyCommand(install, "install", storeId, 0, settingsRevision, catalog);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var accepted = await PostPlugin(client, Extensions + "/apply", command);
            Assert.Equal("completed", accepted.RootElement.GetProperty("status").GetString());
            Assert.Equal(install, accepted.RootElement.GetProperty("journalId").GetGuid());
        }
        await AssertPluginOperation(client, install, storeId, "installed", 1);
        await AssertPluginError(client, Extensions + "/apply", ApplyCommand(Guid.NewGuid(), "remove", storeId, 0, settingsRevision),
            HttpStatusCode.Conflict, "revision_conflict");
        var remove = Guid.NewGuid();
        using (await PostPlugin(client, Extensions + "/apply", ApplyCommand(remove, "remove", storeId, 1, settingsRevision))) { }
        await AssertPluginOperation(client, remove, storeId, "removed", 2);
        await AssertMissing(client, Extensions + "/" + storeId + "/details");
        foreach (var id in new[] { "debug-plugin-update", "debug-plugin-update-notes" })
        {
            var upgrade = Guid.NewGuid();
            using (await PostPlugin(client, Extensions + "/apply", ApplyCommand(upgrade, "upgrade", id, 1, settingsRevision, catalog))) { }
            await AssertPluginOperation(client, upgrade, id, "installed", 2);
            using var details = await Json(client, Extensions + "/" + id + "/details");
            Assert.Equal("0.5.0", details.RootElement.GetProperty("packageVersion").GetString());
        }
        await AssertPluginError(client, Extensions + "/apply",
            ApplyCommand(Guid.NewGuid(), "install", "debug-store-new-host", 0, settingsRevision, catalog),
            HttpStatusCode.Conflict, "extension_host_version_unsupported");
        await AssertPluginError(client, Extensions + "/apply",
            ApplyCommand(Guid.NewGuid(), "remove", "unknown-plugin", 0, settingsRevision), HttpStatusCode.NotFound, "extension_not_installed");
        using (await PostPlugin(client, Extensions + "/catalog/stable/refresh", null)) { }
        await AssertPluginError(client, Extensions + "/apply",
            ApplyCommand(Guid.NewGuid(), "install", storeId, 2, settingsRevision, catalog),
            HttpStatusCode.Conflict, "extension_apply_selection_changed");
        return install;
    }

    private static async Task<Guid> AssertPluginPreferences(HttpClient client)
    {
        const string id = "debug-plugin-disabled";
        using var initial = await Json(client, "/control/v1/events/snapshot");
        var snapshot = initial.RootElement;
        var original = snapshot.GetProperty("state").GetProperty("extensionGeneration").GetString();
        var path = $"/control/v1/events?streamId={snapshot.GetProperty("streamId").GetGuid():D}&afterSequence={snapshot.GetProperty("sequence").GetInt64()}";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stream = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        stream.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await stream.Content.ReadAsStreamAsync(deadline.Token));
        var enabled = await SetPluginPreference(client, id, true);
        await AssertPluginOperation(client, enabled, id, "enabled", 1);
        var observed = false;
        while (await reader.ReadLineAsync(deadline.Token) is { } line)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
            using var frame = JsonDocument.Parse(line[6..]);
            var state = frame.RootElement.GetProperty("data");
            if (state.GetProperty("extensionGeneration").GetString() == original) continue;
            observed = true;
            break;
        }
        Assert.True(observed);
        var disabled = await SetPluginPreference(client, id, false);
        await AssertPluginOperation(client, disabled, id, "disabled", 1);
        return disabled;
    }

    private static async Task<Guid> SetPluginPreference(HttpClient client, string id, bool enabled)
    {
        using var settings = await Json(client, "/control/v1/settings");
        var saved = settings.RootElement.GetProperty("saved");
        var revision = saved.GetProperty("revision").GetInt64();
        var values = JsonNode.Parse(saved.GetProperty("values").GetRawText())!.AsObject();
        var preferences = values["extensions"]!.AsArray();
        var preference = preferences.SingleOrDefault(item => item!["extensionId"]!.GetValue<string>() == id);
        if (preference is not null) preferences.Remove(preference);
        preferences.Add(new JsonObject { ["extensionId"] = id, ["enabled"] = enabled });
        using (await PostPlugin(client, "/control/v1/settings", new { format = "nexus.control.host-settings", version = 1,
            operationId = Guid.NewGuid(), expectedRevision = revision, values })) { }
        var selection = new { extensionId = id, expectedInstalledRevision = 1, expectedSettingsRevision = revision + 1 };
        using var applied = await PostPlugin(client, Extensions + "/reconcile", selection);
        var operation = applied.RootElement.GetProperty("operationId").GetGuid();
        using var replay = await PostPlugin(client, Extensions + "/reconcile", selection);
        Assert.Equal(operation, replay.RootElement.GetProperty("operationId").GetGuid());
        using var list = await Json(client, Extensions);
        var observed = Assert.Single(list.RootElement.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("extensionId").GetString() == id);
        Assert.Equal(enabled, observed.GetProperty("desiredEnabled").GetBoolean());
        Assert.Equal(enabled, observed.GetProperty("activationId").ValueKind == JsonValueKind.String);
        return operation;
    }

    private static async Task<Guid> ChangeLocalCandidates(HttpClient client)
    {
        using var snapshot = await Json(client, Extensions + "/local");
        var candidates = snapshot.RootElement.GetProperty("items").EnumerateArray().ToArray();
        var approve = Guid.NewGuid();
        var approval = Assert.Single(candidates, item => item.GetProperty("state").GetString() == "pendingApproval");
        var reject = Guid.NewGuid();
        var unverified = Assert.Single(candidates, item => item.GetProperty("state").GetString() == "unavailable");
        await Resolve("enable", approval, approve, "installed", 1);
        await Resolve("reject", unverified, reject, "rejected", 0);
        using var rescanned = await PostPlugin(client, Extensions + "/local/scan", new { });
        Assert.Single(rescanned.RootElement.GetProperty("items").EnumerateArray());
        return approve;

        async Task Resolve(string action, JsonElement candidate, Guid operationId, string outcome, long revision)
        {
            using var result = await PostPlugin(client, Extensions + "/local/" + action,
                new { candidateId = candidate.GetProperty("candidateId").GetString(), operationId });
            Assert.Equal(outcome, result.RootElement.GetProperty("status").GetString());
            await AssertPluginOperation(client, operationId, candidate.GetProperty("extensionId").GetString()!, outcome, revision);
        }
    }

    private static async Task EnablePluginTestRemoteAccess(RuntimeInstance instance)
    {
        using var lease = InstanceLease.Acquire(instance, new());
        var database = RuntimeStorage.Initialize(instance, lease);
        using var token = new SecretValue(RemoteToken);
        var secrets = new SecretFieldStore(instance, database, null);
        await secrets.ApplyAsync(Guid.NewGuid(), SecretFieldKey.HostControlBearer(instance.InstanceId), 0,
            SecretDisposition.Set, token, default);
        var settings = HostSettings.Default with { Service = HostSettings.Default.Service with { AllowRemoteAccess = true } };
        File.WriteAllBytes(Path.Combine(new RuntimeLayout(instance).Config, "settings.json"), HostSettingsDocument.Encode(settings, true));
    }

    private static async Task AssertRestrictedPluginCalls(HttpClient local)
    {
        var address = NetworkInterface.GetAllNetworkInterfaces().Where(item => item.OperationalStatus == OperationalStatus.Up &&
            item.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
            .SelectMany(item => item.GetIPProperties().UnicastAddresses).Select(item => item.Address)
            .First(item => item.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(item));
        using var remote = new HttpClient { BaseAddress = new($"http://{address}:{local.BaseAddress!.Port}"), Timeout = local.Timeout };
        remote.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", RemoteToken);
        using var directory = await Json(remote, Extensions);
        Assert.True(directory.RootElement.GetProperty("hasReleaseTrust").GetBoolean());
        await AssertPluginError(remote, Extensions + "/local/scan", new { }, HttpStatusCode.Forbidden, "access_denied");
        await AssertPluginError(remote, Extensions + "/local/enable", new { }, HttpStatusCode.Forbidden, "access_denied");
        await AssertPluginError(remote, Extensions + "/local/reject", new { }, HttpStatusCode.Forbidden, "access_denied");
    }

    private static object ApplyCommand(Guid operationId, string action, string extensionId, long expectedInstalledRevision,
        long expectedSettingsRevision, JsonElement? catalog = null) => new
    {
        format = "nexus.control.extension-apply", version = 1, operationId,
        command = new { action, extensionId, expectedInstalledRevision, expectedSettingsRevision,
            catalog = catalog?.GetProperty("identity"),
            candidate = catalog?.GetProperty("entries").EnumerateArray().Single(item => item.GetProperty("extensionId").GetString() == extensionId) }
    };

    private static string CatalogDetail(JsonElement catalog, string id)
    {
        var identity = catalog.GetProperty("identity");
        return Extensions + $"/catalog/{identity.GetProperty("channel").GetString()}/entries/{id}/details?" +
            $"generationId={identity.GetProperty("generationId").GetGuid():D}&sequence={identity.GetProperty("sequence").GetInt64()}" +
            $"&sha256={identity.GetProperty("sha256").GetString()}";
    }

    private static void AssertReleaseDocuments(JsonDocument details)
    {
        var documents = details.RootElement.GetProperty("documents");
        Assert.StartsWith("# ", documents.GetProperty("README.md").GetString());
        Assert.StartsWith("# ", documents.GetProperty("CHANGELOG.md").GetString());
    }

    private static async Task AssertPluginOperation(HttpClient client, Guid operationId, string id, string outcome, long revision)
    {
        using var result = await Json(client, Extensions + "/operations/" + operationId);
        var state = result.RootElement;
        var operation = state.GetProperty("operation");
        Assert.Equal(operationId, operation.GetProperty("operationId").GetGuid());
        Assert.Equal(operationId, operation.GetProperty("initialJournalId").GetGuid());
        Assert.Equal("completed", operation.GetProperty("status").GetString());
        Assert.Equal(id, state.GetProperty("extensionId").GetString());
        Assert.Equal("committed", state.GetProperty("phase").GetString());
        Assert.Equal(outcome, state.GetProperty("outcome").GetString());
        Assert.Equal(revision, state.GetProperty("resultInstalledRevision").GetInt64());
    }

    private static async Task<JsonDocument> PostPlugin(HttpClient client, string path, object? body)
    {
        using var response = body is null ? await client.PostAsync(path, null) : await client.PostAsJsonAsync(path, body);
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{path} {response.StatusCode} {content}");
        return JsonDocument.Parse(content);
    }

    private static async Task AssertPluginError(HttpClient client, string path, object body, HttpStatusCode status, string code)
    {
        using var response = await client.PostAsJsonAsync(path, body);
        var content = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"{path} {response.StatusCode} {content}");
        using var error = JsonDocument.Parse(content);
        Assert.Equal(code, error.RootElement.GetProperty("code").GetString());
    }

    private static async Task AssertMissing(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
