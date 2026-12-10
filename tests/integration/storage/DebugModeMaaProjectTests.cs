using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using Xunit;

namespace NexusPipeline.StorageTests;

public sealed partial class DebugModeTests
{
    [Fact]
    public async Task InstalledMaaEditorPersistsProtectedInputsOnlyForTheLocalOperatorInSimulation()
    {
        const string extensionId = "maa-framework";
        const string route = "/control/v1/projects/";
        var package = new FastPluginInputs(extensionId);
        RuntimeInstance instance;
        using (var catalog = new ExtensionCatalogFixture(useHostTestTrust: true))
        {
            instance = catalog.Instance;
            var roots = new PayloadApplyRoots(Path.GetDirectoryName(Environment.GetEnvironmentVariable("NEXUS_TEST_HOST_EXE")!)!,
                Path.Combine(instance.RuntimeRoot, "extensions"));
            using var fixture = new InstallRuntimeFixture(savedEnabled: false, originalManifest: package.Manifest,
                originalManifestBytes: package.ManifestBytes, managedPayloadEdit: package.Populate, catalog: catalog, payloadRoots: roots);
            Assert.True((await fixture.InstallAsync()).IsInstalled);
            await fixture.Runtime.DisposeAsync();
        }
        _ = Enable(instance);
        await EnablePluginTestRemoteAccess(instance);
        using (var lease = InstanceLease.Acquire(instance, new()))
        {
            var settings = new HostSettingsStore(RuntimeStorage.Initialize(instance, lease));
            var prior = settings.Read();
            var change = new HostSettingsChange(prior.Revision, prior.Values with { Extensions = [new(extensionId, true)] });
            settings.Commit(HostSettingsStore.Identity(Guid.NewGuid(), "test", change), change, DateTimeOffset.UtcNow);
        }

        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var local = ExecutionClient(address);
            using var remote = ExecutionClient(new Uri($"http://{RemoteAddress()}:{address.Port}"));
            remote.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", RemoteToken);
            var pid = await ExecutionHostPid(local);
            await Switch(local, instance, pid, "light");
            using var automation = await Json(local, AutomationRoute);
            var bundle = automation.RootElement.GetProperty("bundle");
            var script = Assert.Single(bundle.GetProperty("scripts").EnumerateArray(), item =>
                item.TryGetProperty("extensionId", out var id) && id.GetString() == extensionId);
            var scriptId = script.GetProperty("id").GetGuid();
            var bindingId = bundle.GetProperty("bindings").EnumerateArray().First(item => item.GetProperty("scriptId").GetGuid() == scriptId)
                .GetProperty("id").GetGuid();
            using (var directory = await Json(local, Extensions))
            {
                var installed = Assert.Single(directory.RootElement.GetProperty("items").EnumerateArray(), item =>
                    item.GetProperty("extensionId").GetString() == extensionId);
                Assert.True(installed.GetProperty("activationId").ValueKind == JsonValueKind.String, installed.GetRawText());
            }
            using (var frontends = await Json(local, "/control/v1/extensions/frontend"))
                Assert.Contains(frontends.RootElement.GetProperty("extensions").EnumerateArray(), item =>
                    item.GetProperty("manifest").GetProperty("extensionId").GetString() == extensionId);

            var selection = JsonNode.Parse("""
                {"InterfacePath":"interface.json","ClientKind":"mxu","Language":"en_us",
                 "Source":{"Kind":"mxu","Path":"config/mxu.json","InstanceId":"offline"}}
                """)!.AsObject();
            using var preview = await PostPlugin(local, route + "preview", new
            {
                format = "nexus.control.project-command", version = 1, action = "preview", bindingId,
                expectedBindingRevision = 1, extensionId, selection
            });
            var previewId = preview.RootElement.GetProperty("previewId").GetGuid();
            using var page = await PostPlugin(local, route + "page", new
            {
                format = "nexus.control.project-command", version = 1, action = "page", previewId,
                asset = preview.RootElement.GetProperty("rootIndex").GetString()
            });
            using var index = JsonDocument.Parse(page.RootElement.GetProperty("contentBase64").GetBytesFromBase64());
            var fingerprint = index.RootElement.GetProperty("compilation").GetProperty("compilationFingerprint").GetString();
            var key = "input-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint + "/GlobalOptions\0Login\0password")));
            selection["Profile"] = new JsonObject { ["GlobalOptions"] = new JsonObject
            {
                ["Login"] = new JsonObject { ["password"] = new JsonObject { ["$maaSecret"] = key } }
            } };
            var save = new
            {
                format = "nexus.control.project-command", version = 1, action = "select", operationId = Guid.NewGuid(),
                bindingId, expectedBindingRevision = 1, expectedSelectionRevision = 0, extensionId, providerId = extensionId, selection,
                protectedInputs = new[] { new { key, expectedRevision = 0, intent = "set", value = "offline-fixture-password" } }
            };
            await AssertPluginError(remote, route + "select", save, HttpStatusCode.Forbidden, "access_denied");
            using (var saved = await PostPlugin(local, route + "select", save))
                Assert.Equal(1, saved.RootElement.GetProperty("revision").GetInt64());
            var context = new { format = "nexus.control.project-command", version = 1, action = "context", bindingId };
            using (var loaded = await PostPlugin(local, route + "context", context))
            {
                var secret = Assert.Single(loaded.RootElement.GetProperty("protectedInputs").EnumerateArray());
                Assert.Equal(key, secret.GetProperty("key").GetString());
                Assert.True(secret.GetProperty("isConfigured").GetBoolean());
                Assert.DoesNotContain("offline-fixture-password", loaded.RootElement.GetRawText());
            }
            using (var restricted = await PostPlugin(remote, route + "context", context))
            {
                Assert.Empty(restricted.RootElement.GetProperty("protectedInputs").EnumerateArray());
                Assert.DoesNotContain("offline-fixture-password", restricted.RootElement.GetRawText());
            }
            using (var manifest = await Json(remote, "/control/v1/extensions/frontend"))
                Assert.Equal("remote", manifest.RootElement.GetProperty("connectionKind").GetString());
            await Switch(local, instance, pid, "off");
            package.VerifyUnchanged();
        });
    }
}
