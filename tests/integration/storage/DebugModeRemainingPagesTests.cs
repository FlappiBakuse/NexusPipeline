using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

public sealed partial class DebugModeTests
{
    private const string SettingsRoute = "/control/v1/settings";
    private const string FeedRoute = "/control/v1/maintenance/feed/";
    private const string AutomationRoute = "/control/v1/automation";

    [Fact]
    public async Task SimulatedUpdateFeedsAndStartupSettingsStayInTheCurrentGeneration()
    {
        var instance = NewInstance();
        _ = Enable(instance);
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = ExecutionClient(address);
            var pid = await ExecutionHostPid(client);
            using var original = await Json(client, SettingsRoute + "?refreshStartup=true");
            await Switch(client, instance, pid, "light");
            using (var uncached = await Json(client, FeedRoute + "stable"))
                Assert.Equal(JsonValueKind.Null, uncached.RootElement.ValueKind);
            using var stable = await PostPlugin(client, FeedRoute + "stable/refresh", null);
            var current = Assert.Single(stable.RootElement.GetProperty("releases").EnumerateArray());
            Assert.Equal(UpdateReleaseTrust.CurrentVersion, current.GetProperty("hostVersion").GetString());
            using var preview = await PostPlugin(client, FeedRoute + "prerelease/refresh", null);
            var release = Assert.Single(preview.RootElement.GetProperty("releases").EnumerateArray());
            var target = release.GetProperty("hostVersion").GetString()!;
            Assert.True(NexusPipeline.Core.Maintenance.AutomaticUpdatePolicy.CompareVersions(target, UpdateReleaseTrust.CurrentVersion) > 0);
            Assert.Contains("Offline preview", release.GetProperty("releaseNotes").GetString());
            using (var cached = await Json(client, FeedRoute + "prerelease"))
                Assert.Equal(preview.RootElement.GetRawText(), cached.RootElement.GetRawText());
            var operationId = Guid.NewGuid();
            await AssertPluginError(client, "/control/v1/maintenance/prepare", new
            {
                format = "nexus.control.maintenance-prepare", version = 1, operationId,
                feed = preview.RootElement.GetProperty("identity"), hostVersion = target, timing = "now",
                window = new { mode = "headless", visible = false, route = "/" }
            }, HttpStatusCode.Conflict, "debug_update_install_unavailable");
            await AssertMissing(client, "/control/v1/maintenance/operations/" + operationId);

            using var light = await Json(client, SettingsRoute);
            var before = light.RootElement.GetProperty("saved");
            var enabled = !before.GetProperty("values").GetProperty("autoStart").GetBoolean();
            var values = JsonNode.Parse(before.GetProperty("values").GetRawText())!.AsObject();
            values["autoStart"] = enabled;
            using (var saved = await PostPlugin(client, SettingsRoute, new
            {
                format = "nexus.control.host-settings", version = 1, operationId = Guid.NewGuid(),
                expectedRevision = before.GetProperty("revision").GetInt64(), values
            }))
                Assert.Equal(JsonValueKind.Null, saved.RootElement.GetProperty("startupEffect").ValueKind);
            using (var after = await Json(client, SettingsRoute + "?refreshStartup=true"))
            {
                Assert.Equal(enabled, after.RootElement.GetProperty("saved").GetProperty("values").GetProperty("autoStart").GetBoolean());
                Assert.Equal(enabled, after.RootElement.GetProperty("effective").GetProperty("autoStart").GetBoolean());
            }
            using (var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true))
            {
                Assert.Equal(56L, DatabaseConnections.Scalar(connection, "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name NOT LIKE 'sqlite_%';"));
                Assert.Equal(0L, DatabaseConnections.Scalar(connection,
                    "SELECT count(*) FROM startup_registration_current WHERE command_json IS NOT NULL OR pending_json IS NOT NULL;"));
            }
            await Switch(client, instance, pid, "heavy");
            using (var uncached = await Json(client, FeedRoute + "prerelease"))
                Assert.Equal(JsonValueKind.Null, uncached.RootElement.ValueKind);
            using (var heavy = await Json(client, SettingsRoute))
                Assert.Equal(!enabled, heavy.RootElement.GetProperty("effective").GetProperty("autoStart").GetBoolean());
            await Switch(client, instance, pid, "off");
            using var restored = await Json(client, SettingsRoute + "?refreshStartup=true");
            Assert.Equal(original.RootElement.GetProperty("saved").GetRawText(), restored.RootElement.GetProperty("saved").GetRawText());
            Assert.Equal(original.RootElement.GetProperty("effective").GetProperty("autoStart").GetBoolean(),
                restored.RootElement.GetProperty("effective").GetProperty("autoStart").GetBoolean());
        });
    }

    [Fact]
    public async Task SimulatedAccountAvatarAndAutomationAttachmentRoundTrip()
    {
        var instance = NewInstance();
        _ = Enable(instance);
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = ExecutionClient(address);
            var pid = await ExecutionHostPid(client);
            await Switch(client, instance, pid, "light");
            await ChangeSimulationAvatar(client);
            using var before = await Json(client, AutomationRoute);
            var revision = before.RootElement.GetProperty("catalogRevision").GetInt64();
            var script = before.RootElement.GetProperty("bundle").GetProperty("scripts")[5].GetProperty("id").GetGuid();
            var sourceRoot = Path.Combine(Path.GetDirectoryName(instance.RuntimeRoot)!, "exchange");
            Directory.CreateDirectory(sourceRoot);
            await File.WriteAllTextAsync(Path.Combine(sourceRoot, "sample.cmd"), "@echo off\nexit /b 0\n");
            await File.WriteAllBytesAsync(Path.Combine(sourceRoot, "sample.exe"), [1]);
            using var exported = await Json(client, $"{AutomationRoute}/export?revision={revision}&templateScriptId={script:D}");
            var template = JsonNode.Parse(exported.RootElement.GetProperty("bundle").GetRawText())!.AsObject();
            var rootId = template["roots"]![0]!["id"]!.GetValue<string>();
            var id = Guid.NewGuid();
            var sample = new byte[] { 0, 12, 255, 32, 13, 10 };
            var file = Path.Combine(sourceRoot, "exchange-sample.bin");
            await File.WriteAllBytesAsync(file, sample);
            var digest = Convert.ToHexStringLower(SHA256.HashData(sample));
            template["attachments"] = JsonSerializer.SerializeToNode(new[] { new { id, path = "attachments/exchange-sample.bin", sizeBytes = sample.Length, sha256 = digest } });
            var command = new
            {
                format = "nexus.control.automation-import", version = 1, action = "preview", operationId = Guid.NewGuid(),
                expectedRevision = revision, previewDigest = new string('0', 64), bundle = template,
                roots = new[] { new { id = rootId, path = sourceRoot } }, attachments = new[] { new { id, path = file } }
            };
            using var preview = await PostPlugin(client, AutomationRoute + "/import/preview", command);
            Assert.True(preview.RootElement.GetProperty("canApply").GetBoolean(), preview.RootElement.GetRawText());
            using (var unchanged = await Json(client, AutomationRoute))
                Assert.Equal(revision, unchanged.RootElement.GetProperty("catalogRevision").GetInt64());
            using var accepted = await PostPlugin(client, AutomationRoute + "/import/apply", command with
            { action = "apply", previewDigest = preview.RootElement.GetProperty("previewDigest").GetString()! });
            var requestDigest = preview.RootElement.GetProperty("requestDigest").GetString();
            using var result = await Json(client, $"{AutomationRoute}/import/result/{command.operationId}?requestDigest={requestDigest}");
            Assert.Equal("published", result.RootElement.GetProperty("state").GetString());
            var updatedRevision = result.RootElement.GetProperty("catalogRevision").GetInt64();
            Assert.Equal(updatedRevision, accepted.RootElement.GetProperty("catalogRevision").GetInt64());
            using var updated = await Json(client, AutomationRoute);
            var originalIds = before.RootElement.GetProperty("bundle").GetProperty("scripts").EnumerateArray().Select(item => item.GetProperty("id").GetGuid());
            var imported = Assert.Single(updated.RootElement.GetProperty("bundle").GetProperty("scripts").EnumerateArray()
                .Select(item => item.GetProperty("id").GetGuid()).Except(originalIds));
            var exportPath = $"{AutomationRoute}/export";
            using var metadata = await Json(client, $"{exportPath}?revision={updatedRevision}&templateScriptId={imported:D}");
            var attachment = Assert.Single(metadata.RootElement.GetProperty("attachments").EnumerateArray());
            var asset = attachment.GetProperty("id").GetGuid();
            Assert.Equal(digest, attachment.GetProperty("sha256").GetString());
            var content = await client.GetByteArrayAsync($"{exportPath}/{asset:D}/original?revision={updatedRevision}&templateScriptId={imported:D}&sourceSha256={digest}");
            Assert.Equal(sample, content);
            using var multipart = await client.GetAsync($"{exportPath}/files?revision={updatedRevision}&templateScriptId={imported:D}");
            Assert.Equal(HttpStatusCode.OK, multipart.StatusCode);
            Assert.Equal("multipart/form-data", multipart.Content.Headers.ContentType?.MediaType);
            Assert.Contains("name=\"complete\"", await multipart.Content.ReadAsStringAsync());
            await Switch(client, instance, pid, "off");
            await AssertMissing(client, $"{AutomationRoute}/import/result/{command.operationId}?requestDigest={requestDigest}");
        });
    }

    [Fact]
    public async Task SimulatedRemoteBearerKeepsLocalBoundariesAndRestoresTheRealCredential()
    {
        var instance = NewInstance();
        _ = Enable(instance);
        await EnablePluginTestRemoteAccess(instance);
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var local = ExecutionClient(address);
            using var remote = ExecutionClient(new Uri($"http://{RemoteAddress()}:{address.Port}"));
            remote.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", RemoteToken);
            var pid = await ExecutionHostPid(local);
            using (await Json(remote, AutomationRoute)) { }
            await Switch(local, instance, pid, "light");
            using var bearer = await Json(local, "/control/v1/local/secrets/control-bearer");
            const string simulatedToken = "debug-generation-integration-token";
            using (var change = SecretChange("/control/v1/local/control-token/change-from-settings", simulatedToken,
                bearer.RootElement.GetProperty("revision").GetInt64()))
            {
                change.Headers.Add("Origin", address.GetLeftPart(UriPartial.Authority));
                change.Headers.Add("Sec-Fetch-Site", "same-origin");
                using var reply = await local.SendAsync(change);
                Assert.Equal(HttpStatusCode.OK, reply.StatusCode);
            }
            using (var rejected = await remote.GetAsync(AutomationRoute)) Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
            remote.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", simulatedToken);
            using (var automation = await Json(remote, AutomationRoute))
                Assert.NotEmpty(automation.RootElement.GetProperty("bundle").GetProperty("scripts").EnumerateArray());
            using (var status = await remote.GetAsync("/control/v1/debug/state")) Assert.Equal(HttpStatusCode.Forbidden, status.StatusCode);
            await AssertPluginError(remote, "/control/v1/debug/profile", new { }, HttpStatusCode.Forbidden, "access_denied");
            await AssertPluginError(remote, "/control/v1/debug/running", new { }, HttpStatusCode.Forbidden, "access_denied");
            await AssertPluginError(remote, "/control/v1/extensions/local/scan", new { }, HttpStatusCode.Forbidden, "access_denied");

            var subject = Guid.NewGuid();
            string[] fields = [$"/control/v1/secrets/maa-framework/{subject:D}/password",
                $"/control/v1/secrets/debug-plugin-current/{subject:D}/sample"];
            foreach (var path in fields)
            {
                using (var request = SecretChange(path + "/change", "synthetic-test-value", 0))
                using (var changed = await local.SendAsync(request)) Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
                using (var status = await Json(local, path)) Assert.True(status.RootElement.GetProperty("isConfigured").GetBoolean());
                using (var read = await local.PostAsync(path + "/read", null)) Assert.Equal("synthetic-test-value", await read.Content.ReadAsStringAsync());
                using (var read = await remote.PostAsync(path + "/read", null)) Assert.Equal(HttpStatusCode.Forbidden, read.StatusCode);
                using (var request = SecretChange(path + "/change", "synthetic-remote-value", 1))
                using (var denied = await remote.SendAsync(request)) Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            }
            await Switch(local, instance, pid, "heavy");
            remote.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", RemoteToken);
            using (await Json(remote, AutomationRoute)) { }
            await Switch(local, instance, pid, "off");
            using (await Json(remote, AutomationRoute)) { }
            remote.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", simulatedToken);
            using (var rejected = await remote.GetAsync(AutomationRoute)) Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
            foreach (var path in fields)
            {
                using var status = await Json(local, path);
                Assert.False(status.RootElement.GetProperty("isConfigured").GetBoolean());
            }
        });
    }

    private static async Task ChangeSimulationAvatar(HttpClient client)
    {
        using var original = await Json(client, AutomationRoute);
        var account = original.RootElement.GetProperty("bundle").GetProperty("users")[0];
        var id = account.GetProperty("id").GetGuid();
        var revision = Assert.Single(original.RootElement.GetProperty("revisions").EnumerateArray(), item =>
            item.GetProperty("id").GetGuid() == id).GetProperty("revision").GetInt64();
        var user = JsonNode.Parse(account.GetRawText())!.AsObject();
        var avatar = "data:image/png;base64," + DebugSimulationData.PngBase64;
        Assert.NotEqual(avatar, user["avatar"]?.GetValue<string>());
        user["avatar"] = avatar;
        using (await PostPlugin(client, AutomationRoute + "/change", new
        {
            format = "nexus.control.automation-change", version = 1, operationId = Guid.NewGuid(),
            expectedCatalogRevision = original.RootElement.GetProperty("catalogRevision").GetInt64(),
            roots = Array.Empty<object>(), scripts = Array.Empty<object>(), bindings = Array.Empty<object>(),
            queues = Array.Empty<object>(), schedules = Array.Empty<object>(), removed = Array.Empty<object>(),
            users = new[] { new { expectedRevision = revision, value = user } }
        })) { }
        using var updated = await Json(client, AutomationRoute);
        Assert.Equal(avatar, Assert.Single(updated.RootElement.GetProperty("bundle").GetProperty("users").EnumerateArray(), item =>
            item.GetProperty("id").GetGuid() == id).GetProperty("avatar").GetString());
    }

    private static HttpRequestMessage SecretChange(string route, string value, long revision)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = new StringContent(value, Encoding.UTF8, "text/plain") };
        request.Headers.Add("Nexus-Operation-Id", Guid.NewGuid().ToString("D"));
        request.Headers.Add("Nexus-Expected-Revision", revision.ToString(System.Globalization.CultureInfo.InvariantCulture));
        request.Headers.Add("Nexus-Secret-Disposition", "set");
        return request;
    }
}
