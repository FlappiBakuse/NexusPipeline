using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Execution.Judgement;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
internal sealed class InstalledProviderFixture : IAsyncDisposable
{
    internal readonly ExecutionAdmissionFixture Execution = new(otherExtensionId: "fixture-plugin");
    internal readonly ExecutionProviderRegistry Providers = new();
    internal readonly BoundPackageFixture Package;
    internal readonly PayloadApplyRoots Roots;
    internal ExtensionActivator Activator => _runtime.Activator;
    private readonly ExtensionRuntimeLifecycle _runtime;
    private readonly ExtensionInstallService _install;
    private readonly ExtensionApplyRequest _request;
    internal readonly ExecutionAdmissionService Service;
    internal readonly ExecutionRuntimeConsumer Consumer;
    internal readonly string Marker;
    internal readonly string ActivationDirectory;
    internal PlanBuilderFixture Source => Execution.Source;

    internal InstalledProviderFixture(string activationMode = "return")
    {
        Marker = Path.Combine(Source.Root, "installed-provider-ready");
        ActivationDirectory = Path.Combine(Source.Root, "managed-activation");
        Directory.CreateDirectory(ActivationDirectory);
        var nonce = Guid.NewGuid().ToString("N");
        var worker = Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE")!;
        var runtime = JudgementInterpreterLease.Inspect(worker);
        var managed = Environment.GetEnvironmentVariable("NEXUS_MANAGED_EXTENSION_FIXTURE_DLL")
            ?? throw new IOException("NEXUS_MANAGED_EXTENSION_FIXTURE_DLL_required");
        var catalog = Execution.CreateCatalog();
        Package = new("managed-code", manifest =>
        {
            manifest["managed"]!["entryType"] = "Controlled.ManagedExtension";
            manifest["capabilities"] = new JsonArray("execution.drive");
            manifest["permissions"] = new JsonObject { ["processAccess"] = new JsonArray("owned-worker", "selected-upstream") };
            manifest["execution"] = new JsonObject
            {
                ["entryId"] = "main", ["workerEntry"] = "worker/" + Path.GetFileName(worker),
                ["arguments"] = new JsonArray("provider-fixture-worker", "terminal-success", Marker),
                ["protocol"] = "nexus.execution.provider/1", ["configurationResources"] = new JsonArray()
            };
        }, directory =>
        {
            File.Copy(managed, Path.Combine(directory, "entry.dll"), overwrite: true);
            File.WriteAllBytes(Path.Combine(directory, "activation-input.json"),
                JsonSerializer.SerializeToUtf8Bytes(new { Directory = ActivationDirectory, Nonce = nonce, Mode = activationMode }));
            foreach (var relative in runtime.RuntimeFiles.Select(item => item.RelativePath).Append(Path.GetFileName(worker)))
            {
                var path = Path.Combine(directory, "worker", relative);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Copy(Path.Combine(Path.GetDirectoryName(worker)!, relative), path);
            }
        }, catalog);
        Package.Publish();
        var registry = new OperationRecoveryStore(Source.Database);
        _ = registry.PublishVerified(registry.ReadSnapshot().Revision, 0L);
        var parent = Path.Combine(Source.Instance.RuntimeRoot, "extensions"); Directory.CreateDirectory(parent);
        Roots = new(Path.Combine(Source.Root, "host"), parent);
        _runtime = new(Source.Instance, Source.Database, Source.Lease, new(), Roots, Execution.Resources, Execution.Index,
            Providers, Package.ReleaseTrust());
        _runtime.ConfigurePorts(new(null, null, null, null, null, null, null, null, null, null));
        _install = new(Source.Instance, Source.Database, Source.Lease, new(), Roots, Execution.Resources, _runtime);
        var signed = catalog.Store.ReadCached(NexusPipeline.Core.Extensions.ExtensionStoreChannel.Stable)!;
        _request = new(PayloadAction.Install, "fixture-plugin", 0L,
            Source.Settings.Read().Revision, signed.Identity, signed.Entries.Single());
        foreach (var item in runtime.RuntimeFiles)
        {
            var path = Path.Combine(Path.GetDirectoryName(Source.OtherImage)!, item.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(Path.Combine(Path.GetDirectoryName(worker)!, item.RelativePath), path, overwrite: true);
        }
        var definitions = Source.Definitions.Read();
        var script = definitions.Scripts.Single(item => item.Id == Source.OtherScriptId);
        var changes = new AutomationChanges(definitions.Revision, [], [script with
        {
            Limits = new(1, 120, 120), Judgement = new(AutomationJudgementLanguage.Keywords, [], [], null),
            ConfigurationPaths = [], LogPaths = [], UpdateConfigurationAtFinish = true
        }], [], [], [], [], []);
        Source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "installed-provider-fixture", changes),
            changes, DateTimeOffset.UtcNow);
        Service = new(Source.Instance, Source.Database, new(), Source.Lease, Execution.Resources, Execution.Index,
            Execution.Inbox, new(15, 15, 15), payloadRoots: Roots, providers: Providers, observer: null, judgementRuntime: null);
        Consumer = new(Source.Instance, Source.Database, new(), Source.Lease, Execution.Resources, Execution.Index, Execution.Inbox, null, null, null);
    }

    internal string TargetPath => Path.Combine(Roots.ExtensionPayloadRoot, "fixture-plugin");
    internal string ArchivePath => ExtensionReceiptFiles.PackagePath(Source.Instance,
        BlobReference.Content(_request.Candidate!.ArtifactSha256, _request.Candidate.ArtifactBytes));
    internal Task<ExtensionApplyReceipt> InstallAsync(CancellationToken cancellation = default) =>
        _install.RunAsync(Package.OperationId, "local", _request, cancellation, bundleArchive: Package.Archive);

    internal AttemptAcceptanceResult Start() => Service.Start(Guid.NewGuid(), "installed-provider-fixture",
        Source.Request(new BindingTarget(Source.OtherBinding)), DateTimeOffset.UtcNow);

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _runtime.DisposeAsync();
            await Providers.StopMonitorAsync();
        }
        finally { Package.Dispose(); Execution.Dispose(); }
    }
}
