#if NEXUS_FAST_BUILD
using System.Runtime.Versioning;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Settings;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Host.Lifecycle;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Emulation;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class FastHostLoaderTests
{
    [Fact]
    public void ExternalWebRoutesUseTheExplicitAssetInventory()
    {
        foreach (var path in new[] { "/", "/dashboard", "/dispatch", "/queues", "/scripts", "/users", "/emulators",
            "/history", "/plugins", "/notifications", "/settings", "/plugin/game-checkin/checkin", "/index.html" })
            Assert.True(IsPublic(path), path);
        Assert.False(IsPublic("/assets/unlisted.js"));
        Assert.False(IsPublic("/assets/../index.html"));
        Assert.False(IsPublic("/plugin/../assets"));
        Assert.False(IsPublic("/plugin/"));
    }

    [Fact]
    public void RejectsReparsePointsInTheWebInventory()
    {
        var root = TestRoot();
        var web = Path.Combine(root, "web");
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(web);
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(web, "index.html"), "<!doctype html>");
        ControlledJunction.Create(Path.Combine(web, "assets"), outside);
        Assert.Equal("filesystem_reparse_point_rejected", Assert.Throws<IOException>(() => WebAssets.ReadExternalAssets(web)).Message);
    }

    [Fact]
    public void SampleIndexAdmitsAllManifestEntrypoints()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "resources", "fast-plugins");
        var payloads = FastExtensionPayloads.Read(root, new ContractReader());
        Assert.Equal(14, payloads.Count);
        Assert.Equal(5, payloads.Values.Count(payload => payload.Manifest.Frontend is not null));
        Assert.Equal(8, payloads.Values.Count(payload => payload.Manifest.Kind == "data-specialized"));
        Assert.Equal(2, payloads.Values.Count(payload => payload.Contains("debug-fixtures/light.json") &&
            payload.Contains("debug-fixtures/heavy.json")));
        foreach (var payload in payloads.Values)
        {
            using var held = payload.Hold();
            if (payload.Manifest.Frontend is { } frontend)
            {
                Assert.True(payload.Contains(frontend.Entry));
                Assert.All(frontend.Styles!, path => Assert.True(payload.Contains(path)));
            }
            if (payload.Manifest.Specialized is { } adapter) Assert.True(payload.Contains(adapter.AdapterEntry));
        }
        var maa = payloads["maa-framework"];
        Assert.True(maa.Contains(maa.Manifest.Execution!.WorkerEntry));
        Assert.All(maa.Manifest.Managed!.NativeLibraries!, path => Assert.True(maa.Contains(path)));
    }

    [Theory]
    [InlineData("contractFingerprint", "fast_extension_index_invalid")]
    [InlineData("path", "unsupported_filesystem_component")]
    public void RejectsInvalidDevelopmentIndex(string field, string reason)
    {
        var source = Path.Combine(AppContext.BaseDirectory, "resources", "fast-plugins", "index.json");
        var index = JsonNode.Parse(File.ReadAllBytes(source))!.AsObject();
        if (field == "contractFingerprint") index[field] = new string('0', 64);
        else index["extensions"]![0]!["members"]![0]![field] = "../outside";
        var root = TestRoot();
        Directory.CreateDirectory(root);
        File.WriteAllText(Path.Combine(root, "index.json"), index.ToJsonString());
        Assert.Equal(reason, Assert.Throws<IOException>(() => FastExtensionPayloads.Read(root, new ContractReader())).Message);
    }

    [Fact]
    public async Task ProductUpdateWindowIsUnavailable()
    {
        Assert.False(HostMaintenanceController.ProductUpdatesAvailable);
        Assert.Equal(1, await UpdateWindowHost.RunAsync(Environment.ProcessId));
    }

    [Fact]
    public async Task ServesTheSampleFromLiveHostWithoutFormalInstallations()
    {
        var instance = new InstanceRoot(new()).OpenOrCreate(Path.Combine(TestRoot(), "runtime"));
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = new HttpClient { BaseAddress = address, Timeout = TimeSpan.FromSeconds(15) };
            using var spa = await client.GetAsync("/emulators");
            spa.EnsureSuccessStatusCode();
            Assert.Equal("text/html", spa.Content.Headers.ContentType?.MediaType);
            Assert.Contains("frame-ancestors 'none'", Assert.Single(spa.Headers.GetValues("Content-Security-Policy")));
            Assert.Equal("no-referrer", Assert.Single(spa.Headers.GetValues("Referrer-Policy")));
            Assert.Equal(await spa.Content.ReadAsStringAsync(), await client.GetStringAsync("/plugin/game-checkin/checkin"));
            using var blocked = await client.PostAsync("/control/v1/maintenance/feed/stable/refresh", null);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, blocked.StatusCode);
            Assert.Contains("fast_product_updates_unavailable", await blocked.Content.ReadAsStringAsync());
            await VerifyLivePluginsAsync(client);

            var operation = Guid.NewGuid();
            var restartPath = "/control/v1/maintenance/restart/" + operation.ToString("D");
            using var restarted = await client.PostAsync(restartPath, null);
            Assert.Equal(HttpStatusCode.Accepted, restarted.StatusCode);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            while (!deadline.IsCancellationRequested)
            {
                try
                {
                    using var ready = await client.GetAsync(restartPath, deadline.Token);
                    if (ready.IsSuccessStatusCode) break;
                }
                catch (HttpRequestException) { }
                await Task.Delay(100, deadline.Token);
            }
            deadline.Token.ThrowIfCancellationRequested();
            await VerifyLivePluginsAsync(client);
            AssertNoFormalInstallations(instance);
        });
        Assert.False(File.Exists(Path.Combine(instance.RuntimeRoot, "extensions", "registry.json")));
    }

    [Fact]
    public void LoadsTheSampleDebugDocumentsWithoutFormalInstallations()
    {
        var instance = new InstanceRoot(new()).OpenOrCreate(Path.Combine(TestRoot(), "runtime"));
        using var lease = InstanceLease.Acquire(instance, new());
        var database = RuntimeStorage.Initialize(instance, lease);
        DebugExtensionFixtures.Load(instance, database, DebugProfile.Light);
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: false))
            Assert.Equal(2L, DatabaseConnections.Scalar(connection,
                "SELECT COUNT(DISTINCT extension_id) FROM extension_documents WHERE extension_id IN ('game-checkin','game-activities');"));
        AssertNoFormalInstallations(instance);
    }

    [Fact]
    public async Task DiscoversAdapterTasksAndResolvesCompilerWorkerAndEmulatorFromTheSample()
    {
        using var fixture = new ExecutionAdmissionFixture(saved: false, otherExtensionId: "bettergi");
        var source = fixture.Source;
        var contracts = new ContractReader();
        var roots = new PayloadApplyRoots(AppContext.BaseDirectory, Path.Combine(source.Instance.RuntimeRoot, "extensions"));
        var providers = new ExecutionProviderRegistry();
        var secrets = new SecretAccessPolicy(source.Instance, source.Database, source.Lease, fixture.Resources);
        await using var runtime = new ExtensionRuntimeLifecycle(source.Instance, source.Database, source.Lease,
            contracts, roots, fixture.Resources, fixture.Index, providers, null);
        runtime.ConfigurePorts(new(null, null, secrets, null, null, null, null, null, null, null));
        SavePreference(source.Settings, "game-checkin", false);
        var adapters = runtime.CreateAdapterService(secrets);
        await runtime.StartAsync(default);
        var payloads = FastExtensionPayloads.ForApplication(roots.HostPayloadRoot, contracts, required: true);
        foreach (var payload in payloads.Values.Where(value => value.Manifest.Specialized is not null))
        {
            var adapter = runtime.Activator.RequirePublishedRuntime(payload.Manifest.ExtensionId).RequireAdapter();
            var script = Path.Combine(payload.Evidence.TargetPath, payload.Manifest.Specialized!.AdapterEntry);
            Assert.Equal(File.ReadAllBytes(script), adapter.ReadInputs().Script);
            if (payload.Manifest.Kind == "data-specialized")
            {
                var id = payload.Manifest.ExtensionId;
                var discoveredSource = adapter.DiscoverSource(Guid.NewGuid(), id, _ => "[]", _ => "null", default, edit: false);
                Assert.Equal(id, discoveredSource.ExtensionId);
                Assert.Equal("response", discoveredSource.Direction);
            }
        }

        var selection = BindBettergi(source, payloads["bettergi"].Evidence.Metadata.Revision);
        var discovered = await adapters.DiscoverAsync("fast-loader", selection, default, null);
        Assert.Equal("bettergi:mail", Assert.Single(discovered.Tasks).TaskId);
        var repeated = await adapters.DiscoverAsync("fast-loader", selection with { OperationId = Guid.NewGuid() }, default, null);
        Assert.Equal(discovered.Tasks.Select(item => item.TaskId), repeated.Tasks.Select(item => item.TaskId));

        using var compilation = new ProjectCompilerInstallation(source.Instance, source.Database, contracts, roots,
            runtime.Activator, "maa-framework");
        Assert.Contains("project", compilation.Manifest.Managed!.Compilers!);
        using var worker = providers.Acquire("maa-framework");
        Assert.Equal(Path.Combine(payloads["maa-framework"].Evidence.TargetPath, "worker", "NexusPipeline.MaaWorker.exe"),
            worker.Use(package => package.Worker.Path));
        var installed = new EmulatorInstalledReader(source.Instance, source.Database, contracts, roots, runtime.Activator);
        using var emulator = installed.Open("emulator-support", "emulator.provide");
        installed.Require(emulator);

        var revision = SavePreference(source.Settings, "bettergi", false);
        var state = await runtime.ReconcileAsync(new("bettergi", selection.ExpectedInstalledRevision, revision), default);
        Assert.False(state.DesiredEnabled);
        Assert.Null(state.ActivationId);
        revision = SavePreference(source.Settings, "bettergi", true);
        state = await runtime.ReconcileAsync(new("bettergi", selection.ExpectedInstalledRevision, revision), default);
        Assert.NotNull(state.ActivationId);
        AssertNoFormalInstallations(source.Instance);
    }

    private static AdapterSelection BindBettergi(PlanBuilderFixture source, long installedRevision)
    {
        var definitions = source.Definitions.Read();
        var original = definitions.Scripts.Single(item => item.Id == source.OtherScriptId);
        var selector = new ConfigurationSelector([new ConfigurationProperty("TaskEnabledList")]);
        var resource = new AutomationAdapterResource("one-dragon", 0, "", 1, ConfigurationSyntax.Json,
            new([new(selector, true)], [new(selector, true)], []));
        var changes = new AutomationChanges(definitions.Revision, [], [original with
        {
            ConfigurationPaths = definitions.Scripts.Single(item => item.Id == source.ScriptId).ConfigurationPaths,
            AdapterResources = [resource], UpdateConfigurationAtFinish = true
        }], [], [], [], [], []);
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "fast-loader", changes), changes, DateTimeOffset.UtcNow);
        definitions = source.Definitions.Read();
        var script = definitions.Scripts.Single(item => item.Id == original.Id);
        resource = script.AdapterResources.Single();
        var binding = definitions.Bindings.Single(item => item.Id == source.OtherBinding);
        File.WriteAllText(source.Configuration, """{"TaskEnabledList":{"mail":true},"TaskDefinitions":{"mail":"Mail"},"CompletionAction":"Exit"}""");
        var tree = new RuntimeTreeTransfer(new(SnapshotBudget.Default), new(source.Instance, new())).Capture(source.Configuration, default).Snapshot;
        var store = new ConfigurationRevisionStore(source.Instance, source.Database, new());
        var saved = new ConfigurationRevisionChange(new(binding.Id, resource.ResourceId), 0, binding.Revision,
            AdapterConfigurationPolicy.Contract(script, resource), tree, ConfigurationUpdateKind.Manual);
        store.Commit(ConfigurationRevisionStore.Identity(Guid.NewGuid(), "fast-loader", saved), saved, DateTimeOffset.UtcNow);
        return new(Guid.NewGuid(), binding.Id, binding.Revision, "bettergi", installedRevision, [new(resource.ResourceId, 1, "")], default);
    }

    private static long SavePreference(HostSettingsStore store, string id, bool enabled)
    {
        var before = store.Read();
        var change = new HostSettingsChange(before.Revision, before.Values with
            { Extensions = [.. before.Values.Extensions.Where(item => item.ExtensionId != id), new(id, enabled)] });
        return store.Commit(HostSettingsStore.Identity(Guid.NewGuid(), "fast-loader", change), change, DateTimeOffset.UtcNow).Saved.Revision;
    }

    private static async Task VerifyLivePluginsAsync(HttpClient client)
    {
        var payloads = FastExtensionPayloads.ForApplication(AppContext.BaseDirectory, new ContractReader(), required: true);
        var rows = await client.GetFromJsonAsync<JsonElement>("/control/v1/extensions");
        var states = rows.GetProperty("items").Deserialize<ExtensionRuntimeState[]>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(payloads.Keys.Order(), states.Select(item => item.ExtensionId).Order());
        foreach (var state in states)
        {
            var payload = payloads[state.ExtensionId];
            Assert.True(state.ActivationId.HasValue, $"{state.ExtensionId}: {state.UnavailableReason}");
            Assert.Equal(payload.Evidence.Metadata.Revision, state.InstalledRevision);
            var details = await client.GetFromJsonAsync<JsonElement>($"/control/v1/extensions/{state.ExtensionId}/details");
            Assert.Equal(payload.Evidence.Metadata.Package.ArchiveSha256, details.GetProperty("artifactSha256").GetString());
            if (payload.Manifest.Frontend is null) continue;
            var frontend = $"/control/v1/extensions/{state.ExtensionId}/frontend/{state.ActivationId:D}/assets";
            foreach (var (asset, file, mime) in new[] { ("entry", "main.js", "text/javascript"), ("0", "main.css", "text/css") })
            {
                using var response = await client.GetAsync($"{frontend}/{asset}");
                response.EnsureSuccessStatusCode();
                Assert.Equal(mime, response.Content.Headers.ContentType?.MediaType);
                Assert.Equal(File.ReadAllBytes(Path.Combine(payload.Evidence.TargetPath, "frontend", file)),
                    await response.Content.ReadAsByteArrayAsync());
            }
        }
    }

    private static void AssertNoFormalInstallations(RuntimeInstance instance)
    {
        var layout = new RuntimeLayout(instance);
        Assert.False(File.Exists(Path.Combine(instance.RuntimeRoot, "extensions", "registry.json")));
        using var connection = DatabaseConnections.Open(layout.Database, readOnly: true, allowPooling: false);
        Assert.Equal(0L, DatabaseConnections.Scalar(connection, "SELECT COUNT(*) FROM extension_installations;"));
        Assert.Equal(0L, DatabaseConnections.Scalar(connection, "SELECT COUNT(*) FROM extension_catalog_acceptances;"));
    }

    private static string TestRoot() =>
        Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "fast-loader-" + Guid.NewGuid().ToString("N"));

    private static bool IsPublic(string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = HttpMethods.Get;
        context.Request.Path = path;
        return WebAssets.IsPublic(context);
    }
}
#endif
