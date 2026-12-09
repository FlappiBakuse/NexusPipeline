using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Settings;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class OfflineRemovalTests
{
    [Theory]
    [InlineData("contractFingerprint")]
    [InlineData("capabilities")]
    public async Task IsolatesAnIncompatibleManifestAndRemovesItWithoutTrust(string field)
    {
        using var fixture = new InstallRuntimeFixture(savedEnabled: true);
        var owner = fixture.Package.Catalog;
        var settings = new HostSettingsStore(owner.Database);
        await InstallPairAsync(fixture, field);
        ExtensionRuntimeLifecycle Runtime(ExtensionReleaseTrust? trust) => new(owner.Instance, owner.Database, owner.Lease,
            owner.Contracts, fixture.Roots, owner.Resources, owner.Index, new(), trust);
        await using (var runtime = Runtime(fixture.Package.ReleaseTrust()))
        {
            runtime.ConfigurePorts(new(null, null, null, null, null, null, null));
            await runtime.StartAsync(default);
            var states = runtime.ReadStates();
            Assert.NotNull(Assert.Single(states, state => state.ExtensionId == "healthy-fixture").ActivationId);
            var incompatible = Assert.Single(states, state => state.ExtensionId == "fixture-plugin");
            Assert.True(incompatible.IsInstalled && incompatible.DesiredEnabled);
            Assert.False(incompatible.IsUnofficial);
            Assert.Null(incompatible.ActivationId);
            Assert.Equal(ExtensionManifestAdmission.Incompatible, incompatible.UnavailableReason);
            Assert.Equal(incompatible, Assert.Single(DebugSimulationExtensions.Project(DebugProfile.Light, states),
                state => state.ExtensionId == incompatible.ExtensionId));
            Assert.DoesNotContain(incompatible.ExtensionId, DebugSimulationExtensions.ReadAvailable(owner.Instance, owner.Database, DebugProfile.Light));
            var details = new ExtensionDetailsReader(owner.Instance, owner.Database, owner.Lease, owner.Contracts, fixture.Roots);
            Assert.Null(details.Read(incompatible.ExtensionId)!.Manifest);
            Assert.Equal(1, details.Read(incompatible.ExtensionId)!.InstalledRevision);
        }

        await using (var runtime = Runtime(null))
        {
            await using var packages = new ExtensionPackageService(owner.Instance, owner.Database, owner.Lease, owner.Contracts,
                fixture.Roots, owner.Resources, owner.Index, runtime, (Func<HttpClient>?)null);
            Assert.False(packages.HasReleaseTrust);
            await packages.ApplyAsync(Guid.NewGuid(), "local",
                new(ExtensionApplyAction.Remove, "fixture-plugin", 1, settings.Read().Revision, null, null), default);
            Assert.False(Directory.Exists(fixture.Target));
        }

        await using var restarted = Runtime(fixture.Package.ReleaseTrust());
        restarted.ConfigurePorts(new(null, null, null, null, null, null, null));
        await restarted.StartAsync(default);
        var final = restarted.ReadStates();
        Assert.Equal("healthy-fixture", Assert.Single(final, state => state.IsInstalled).ExtensionId);
        Assert.Equal(2, Assert.Single(final, state => !state.IsInstalled).InstalledRevision);
    }

    [Fact]
    public async Task ShowsAndRemovesTheIncompatiblePluginInEdge()
    {
        var browser = Required("NEXUS_TEST_BROWSER_EXE");
        var modules = Required("NEXUS_BROWSER_MODULES");
        var node = Required("NEXUS_BROWSER_NODE");
        var script = Required("NEXUS_PLUGIN_ISOLATION_BROWSER_SCRIPT");
        var output = Required("NEXUS_PLUGIN_ISOLATION_SCREENSHOTS");
        string runtime;
        using (var owner = new ExtensionCatalogFixture(useHostTestTrust: true))
        {
            runtime = owner.Instance.RuntimeRoot;
            var roots = new PayloadApplyRoots(AppContext.BaseDirectory, Path.Combine(runtime, "extensions"));
            using var fixture = new InstallRuntimeFixture(savedEnabled: true, catalog: owner, payloadRoots: roots);
            await InstallPairAsync(fixture, "contractFingerprint");
        }
        await RuntimeStorageTests.WithHost(runtime, async address =>
        {
            var start = new ProcessStartInfo(node) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var value in new[] { script, address.ToString(), browser, modules, output }) start.ArgumentList.Add(value);
            using var process = Process.Start(start)!;
            var errors = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60)); }
            finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            Assert.True(process.ExitCode == 0, await errors);
        });

        static string Required(string name) => Environment.GetEnvironmentVariable(name) ?? throw new IOException(name + " is required");
    }

    private static async Task InstallPairAsync(InstallRuntimeFixture fixture, string field)
    {
        var owner = fixture.Package.Catalog;
        await fixture.InstallAsync();
        var source = fixture.ReadInstalled()!;
        var healthyManifest = JsonNode.Parse(source.ManifestBytes)!.AsObject();
        healthyManifest["extensionId"] = "healthy-fixture";
        healthyManifest["artifactName"] = "HealthyFixture";
        healthyManifest["displayName"] = "Healthy fixture";
        using var healthy = new BoundPackageFixture("data-specialized", catalog: owner, originalManifest: healthyManifest,
            payloadEdit: path =>
            {
                Directory.CreateDirectory(Path.Combine(path, "adapter"));
                File.Copy(Path.Combine(fixture.Target, "adapter", "main.js"), Path.Combine(path, "adapter", "main.js"));
            });
        healthy.Publish(sequence: 2);
        var signed = owner.Store.ReadCached(ExtensionStoreChannel.Stable)!;
        var revision = new HostSettingsStore(owner.Database).Read().Revision;
        await fixture.Installer.RunAsync(healthy.OperationId, "local",
            new(PayloadAction.Install, "healthy-fixture", 0, revision, signed.Identity, healthy.AcceptedEntry),
            default, bundleArchive: healthy.Archive);
        await fixture.Runtime.DisposeAsync();

        JsonNode invalid = field == "contractFingerprint" ? JsonValue.Create(new string('0', 64))! : new JsonArray("obsolete");
        WriteInstallation(owner, source with { ManifestBytes = ExtensionCatalogFixture.Edit(source.ManifestBytes, field, invalid) }, 1);
    }

    [Fact]
    public async Task CapacityCountsOnlyInstalledRowsIncludingReinstalls()
    {
        using var fixture = new InstallRuntimeFixture();
        await fixture.InstallAsync();
        var owner = fixture.Package.Catalog;
        var source = fixture.ReadInstalled()!;
        ExtensionInstallation Row(string id, long revision, bool installed) => source with { Metadata = source.Metadata with
        {
            ExtensionId = id, Revision = revision, IsInstalled = installed, InstallOperationId = Guid.NewGuid()
        } };
        owner.Database.Write((connection, transaction) =>
        {
            for (var index = 0; index < 255; index++)
                WriteCapacityRow(connection, transaction, Row($"capacity-{index}", 1, true), 0);
            return true;
        }, durable: true);
        void Save(string id, long revision, bool installed) => owner.Database.Write((connection, transaction) =>
        {
            WriteCapacityRow(connection, transaction, Row(id, revision, installed), revision - 1);
            return true;
        }, durable: true);
        Assert.Equal("extension_runtime_installation_capacity", Assert.Throws<ExtensionApplyException>(() => Save("another-fixture", 1, true)).Message);
        Save("fixture-plugin", 2, false);
        Save("another-fixture", 1, true);
        Assert.Equal("extension_runtime_installation_capacity", Assert.Throws<ExtensionApplyException>(() => Save("fixture-plugin", 3, true)).Message);
        Save("another-fixture", 2, false);
        Save("fixture-plugin", 3, true);
        Assert.Equal(3, fixture.ReadInstalled()!.Metadata.Revision);
    }

    private static void WriteCapacityRow(Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction transaction, ExtensionInstallation row, long expectedRevision)
    {
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO operations(operation_id,subject_id,request_digest,operation_kind,status,created_at)
            VALUES($0,'local',$1,'extensions.apply','completed',$2);
            """, row.Metadata.InstallOperationId, row.Metadata.Package.ArchiveSha256, DateTimeOffset.UtcNow.ToString("O"));
        ExtensionInstalledRows.WriteInside(connection, transaction, row, expectedRevision);
    }

    private static void WriteInstallation(ExtensionCatalogFixture owner, ExtensionInstallation row, long expectedRevision) =>
        owner.Database.Write((connection, transaction) =>
        {
            ExtensionInstalledRows.WriteInside(connection, transaction, row, expectedRevision);
            return true;
        }, durable: true);

    [Fact(DisplayName = "A Real Cold Installation Can Be Removed Without Provisioning New Package Trust Or Contacting A Network")]
    public async Task RemovesWithoutNetwork()
    {
        using var fixture = new InstallRuntimeFixture();
        await fixture.InstallAsync();
        await fixture.Runtime.DisposeAsync();
        var owner = fixture.Package.Catalog;
        var (database, lease, resources, index) = (owner.Database, owner.Lease, owner.Resources, owner.Index);
        await using var runtime = new ExtensionRuntimeLifecycle(owner.Instance, database, lease, owner.Contracts,
            fixture.Roots, resources, index, new(), null);
        await runtime.StartAsync(default);
        var original = Assert.Single(runtime.ReadStates()); Assert.True(original.IsInstalled); Assert.Null(original.ActivationId);
        Assert.Equal("extension_release_trust_unprovisioned", original.UnavailableReason);
        var settings = new HostSettingsStore(database).Read();
        await using var packages = new ExtensionPackageService(owner.Instance, database, lease, new(), fixture.Roots,
            resources, index, runtime, (Func<HttpClient>?)null);
        Assert.False(packages.HasReleaseTrust);
        var id = Guid.NewGuid(); var command = new ExtensionApplyCommand(ExtensionApplyAction.Remove,
            "fixture-plugin", 1, settings.Revision, null, null);
        var accepted = await packages.ApplyAsync(id, "local", command, default);
        var queries = new ExtensionQueryService(owner.Instance, lease, database, new(), fixture.Roots);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        ExtensionApplyState result;
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            result = queries.Read(id, "local")!;
            if (result.Outcome == ExtensionApplyOutcome.Removed) break;
            await Task.Delay(25, timeout.Token);
        }
        Assert.Null(result.Operation.InitialJournalId); Assert.Equal(2, result.ResultInstalledRevision);
        Assert.False(result.ResultIsInstalled); Assert.Null(result.HistoricalActivationId);
        var state = Assert.Single(runtime.ReadStates()); Assert.False(state.IsInstalled); Assert.Null(state.ActivationId);
        Assert.Null(state.UnavailableReason);
        var replay = await packages.ApplyAsync(id, "local", command, default); Assert.Equal("completed", replay.Status);
        Assert.Equal(accepted.JournalId, replay.JournalId);
        Assert.Equal(settings.Revision, new HostSettingsStore(database).Read().Revision);
        Assert.False(Directory.Exists(Path.Combine(fixture.Roots.ExtensionPayloadRoot, "fixture-plugin")));
    }
}
