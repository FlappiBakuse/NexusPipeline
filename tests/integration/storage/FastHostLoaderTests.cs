#if NEXUS_FAST_BUILD
using System.Runtime.Versioning;
using System.Text.Json;
using System.Security.Cryptography;
using NexusPipeline.Extensibility.Compilation;
using NexusPipeline.Extensibility;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Settings;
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
    public async Task IgnoresMissingPersistentPayloadWhenAFastPayloadOwnsTheId()
    {
        using var fixture = new InstallRuntimeFixture();
        await fixture.InstallAsync();
        await fixture.Runtime.DisposeAsync();
        var owner = fixture.Package.Catalog;
        var installed = fixture.ReadInstalled()!;
        var id = installed.Metadata.ExtensionId;
        var directory = Path.Combine(fixture.Roots.HostPayloadRoot, "resources", "fast-plugins");
        Directory.CreateDirectory(directory);
        Directory.Move(fixture.Package.Deployed, Path.Combine(directory, id));
        var members = installed.Files.Entries.Where(entry => entry.Kind == FileObjectKind.File)
            .Select(entry => new { path = entry.RelativePath, sizeBytes = entry.SizeBytes, sha256 = entry.Sha256 });
        File.WriteAllBytes(Path.Combine(directory, "index.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "nexus.fast.plugins", version = 1, sdkVersion = SdkIdentity.Version,
            contractFingerprint = SdkIdentity.ContractFingerprint, extensions = new[] { new { extensionId = id, members } }
        }));
        Directory.Delete(fixture.Target, recursive: true);
        await using var runtime = new ExtensionRuntimeLifecycle(owner.Instance, owner.Database, owner.Lease,
            owner.Contracts, fixture.Roots, owner.Resources, owner.Index, new(), null);
        await runtime.ReconcileFilesAsync(default);
        Assert.True(fixture.ReadInstalled()!.Metadata.IsInstalled);
        Assert.True(Assert.Single(runtime.ReadStates()).IsDevelopmentManaged);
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
        runtime.ConfigurePorts(new(null, null, secrets, null, null, null, null));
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

        var compilation = new ProjectCompilerInstallation(source.Instance, source.Database, contracts, roots,
            runtime.Activator, "maa-framework");
        Assert.Contains("project", compilation.Manifest.Managed!.Compilers!);
        var preview = await runtime.Activator.Compilers.UseAsync("maa-framework", "project", (compiler, _) =>
            compiler.CompileAsync(new MaaPreviewSource(), JsonSerializer.SerializeToElement(new
            {
                InterfacePath = "interface.json", ClientKind = "mxu", SourcePreview = true,
                Source = new { Kind = "mxu", Path = "config/mxu.json", InstanceId = "one" }
            }), default), default);
        Assert.False(preview.CanExecute);
        Assert.Equal("editor-index", preview.PreviewIndex);
        var index = Assert.Single(preview.Assets, asset => asset.Name == preview.PreviewIndex);
        Assert.Equal(CompiledAssetKind.Index, index.Kind);
        using var editor = JsonDocument.Parse(index.Content);
        Assert.NotEmpty(editor.RootElement.EnumerateObject());
        using var worker = providers.Acquire("maa-framework");
        Assert.Equal(Path.Combine(payloads["maa-framework"].Evidence.TargetPath, "worker", "NexusPipeline.MaaWorker.exe"),
            worker.Use(package => package.Worker.Path));
        var installed = new EmulatorInstalledReader(source.Instance, source.Database, contracts, roots, runtime.Activator);
        var emulator = installed.Open("emulator-support", "emulator.provide");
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
        var tree = new FileTreeScanner(SnapshotBudget.Default).CaptureArchive(source.Configuration, new(source.Instance, new()), default).Snapshot;
        var store = new ProfileSnapshotService.Revisions(source.Instance, source.Database, new());
        var saved = new ConfigurationRevisionChange(new(binding.Id, resource.ResourceId), 0, binding.Revision,
            AdapterConfigurationPolicy.Contract(script, resource), tree, ConfigurationUpdateKind.Manual);
        store.Commit(ProfileSnapshotService.Revisions.Identity(Guid.NewGuid(), "fast-loader", saved), saved, DateTimeOffset.UtcNow);
        return new(Guid.NewGuid(), binding.Id, binding.Revision, "bettergi", installedRevision, [new(resource.ResourceId, 1, "")], default);
    }

    private static long SavePreference(HostSettingsStore store, string id, bool enabled)
    {
        var before = store.Read();
        var change = new HostSettingsChange(before.Revision, before.Values with
            { Extensions = [.. before.Values.Extensions.Where(item => item.ExtensionId != id), new(id, enabled)] });
        return store.Commit(HostSettingsStore.Identity(Guid.NewGuid(), "fast-loader", change), change, DateTimeOffset.UtcNow).Saved.Revision;
    }

    private static void AssertNoFormalInstallations(RuntimeInstance instance)
    {
        var layout = new RuntimeLayout(instance);
        Assert.False(File.Exists(Path.Combine(instance.RuntimeRoot, "extensions", "registry.json")));
        using var connection = DatabaseConnections.Open(layout.Database, readOnly: true, allowPooling: false);
        Assert.Equal(0L, DatabaseConnections.Scalar(connection, "SELECT COUNT(*) FROM extensions;"));
        Assert.Equal(0L, DatabaseConnections.Scalar(connection, "SELECT COUNT(*) FROM extension_catalog_acceptances;"));
    }

    private sealed class MaaPreviewSource : ISelectedSource
    {
        public IReadOnlyList<SourceConfiguration> Configurations => [];

        public ValueTask<SourceDirectory> ListAsync(string path, CancellationToken cancellation) =>
            ValueTask.FromResult(path switch
            {
                "" => new SourceDirectory(true, [new("interface.json", SourceEntryKind.File, "interface.json"),
                    new("config", SourceEntryKind.Directory, "config"), new("resource", SourceEntryKind.Directory, "resource")]),
                "config" => new(true, [new("mxu.json", SourceEntryKind.File, "config/mxu.json")]),
                "resource" => new(true, []),
                _ => new(false, [])
            });

        public ValueTask<SourceFile?> ReadAsync(string path, CancellationToken cancellation)
        {
            ReadOnlySpan<byte> content = path switch
            {
                "interface.json" => """
                    {"interface_version":2,"name":"fixture","version":"1.0",
                    "controller":[{"name":"PC","type":"Win32"}],"resource":[{"name":"Official","path":["resource"]}],
                    "task":[{"name":"Daily","entry":"DailyEntry","default_check":true}]}
                    """u8,
                "config/mxu.json" => """
                    {"version":"1.0","instances":[{"id":"one","controllerName":"PC","resourceName":"Official",
                    "tasks":[{"id":"task-1","taskName":"Daily","enabled":true,"optionValues":{}}]}]}
                    """u8,
                _ => []
            };
            return ValueTask.FromResult<SourceFile?>(content.IsEmpty ? null :
                new(path, Convert.ToHexStringLower(SHA256.HashData(content)), path, content.ToArray()));
        }
    }

}
#endif
