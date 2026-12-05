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

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class OfflineRemovalTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitsForMissingPluginResources(bool restore)
    {
        await using var fixture = new InstallationCrashFixture("committed");
        await fixture.StartAsync(); Assert.True((await fixture.StopAsync()).CompleteJobStopped);
        using var lease = InstanceLease.Acquire(fixture.Instance, new());
        var database = NexusStateDatabase.OpenExisting(fixture.Instance, Path.Combine(fixture.Package.Root, "inspection"),
            new JournalStartupAdmission(fixture.Instance, new(), fixture.Roots, null, null), null);
        var index = new StartupJournalRecovery(fixture.Instance, new(), database, fixture.Roots, null).Recover(lease);
        var resources = new ResourceLeaseManager(new HostLifecycle(index, TimeProvider.System));
        await using var runtime = new ExtensionRuntimeLifecycle(fixture.Instance, database, lease, new(),
            fixture.Roots, resources, index, new(), null);
        var target = Path.Combine(fixture.Roots.ExtensionPayloadRoot, "fixture-plugin");
        var moved = Path.Combine(fixture.Package.Root, "temporarily-removed");
        using (resources.TryAcquire(Guid.NewGuid(), [new("extension:fixture-plugin", ResourceClaimMode.Reference)]).Lease!)
        {
            Directory.Move(target, moved);
            await runtime.ReconcileFilesAsync(default);
            var waiting = Assert.Single(runtime.ReadStates());
            Assert.True(waiting.IsInstalled); Assert.Equal("extension_files_removed", waiting.UnavailableReason);
            Assert.Single(runtime.ReadExternalRemovals().Waiting);
            if (restore) Directory.Move(moved, target);
        }
        await runtime.ReconcileFilesAsync(default);
        if (restore)
        {
            Assert.True(Assert.Single(runtime.ReadStates()).IsInstalled);
            Assert.Empty(runtime.ReadExternalRemovals().Waiting);
            Assert.Empty(runtime.ReadExternalRemovals().Removed);
            Assert.ThrowsAny<IOException>(() => Directory.Move(target, moved));
            return;
        }
        Assert.False(Assert.Single(runtime.ReadStates()).IsInstalled);
        Assert.Empty(runtime.ReadExternalRemovals().Waiting);
        Assert.Single(runtime.ReadExternalRemovals().Removed);
        await runtime.ReconcileFilesAsync(default);
        Assert.Equal(2, Assert.Single(runtime.ReadStates()).InstalledRevision);
    }

    [Fact(DisplayName = "A Real Cold Installation Can Be Removed Without Provisioning New Package Trust Or Contacting A Network")]
    public async Task RemovesWithoutNetwork()
    {
        await using var fixture = new InstallationCrashFixture("committed");
        await fixture.StartAsync(); Assert.True((await fixture.StopAsync()).CompleteJobStopped);
        using var lease = InstanceLease.Acquire(fixture.Instance, new());
        var database = NexusStateDatabase.OpenExisting(fixture.Instance, Path.Combine(fixture.Package.Root, "inspection"),
            new JournalStartupAdmission(fixture.Instance, new(), fixture.Roots, null, null), null);
        var index = new StartupJournalRecovery(fixture.Instance, new(), database, fixture.Roots, null).Recover(lease);
        var resources = new ResourceLeaseManager(new HostLifecycle(index, TimeProvider.System));
        await using var runtime = new ExtensionRuntimeLifecycle(fixture.Instance, database, lease, new(),
            fixture.Roots, resources, index, new(), null);
        await runtime.StartAsync(default);
        var original = Assert.Single(runtime.ReadStates()); Assert.True(original.IsInstalled); Assert.Null(original.ActivationId);
        Assert.Equal("extension_release_trust_unprovisioned", original.UnavailableReason);
        var settings = new HostSettingsStore(database).Read();
        await using var packages = new ExtensionPackageService(fixture.Instance, database, lease, new(), fixture.Roots,
            resources, index, runtime, (Func<HttpClient>?)null);
        Assert.False(packages.HasReleaseTrust);
        var id = Guid.NewGuid(); var command = new ExtensionApplyCommand(ExtensionApplyAction.Remove,
            "fixture-plugin", 1, settings.Revision, null, null);
        var accepted = await packages.ApplyAsync(id, "local", command, default);
        var queries = new ExtensionQueryService(fixture.Instance, lease, database, new(), fixture.Roots);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        ExtensionApplyState result;
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            result = queries.Read(id, "local")!;
            if (result.Outcome == ExtensionApplyOutcome.Removed) break;
            await Task.Delay(25, timeout.Token);
        }
        Assert.Equal(accepted.JournalId, result.Operation.InitialJournalId); Assert.Equal(2, result.ResultInstalledRevision);
        Assert.False(result.ResultIsInstalled); Assert.Null(result.HistoricalActivationId);
        var state = Assert.Single(runtime.ReadStates()); Assert.False(state.IsInstalled); Assert.Null(state.ActivationId);
        Assert.Null(state.UnavailableReason);
        var replay = await packages.ApplyAsync(id, "local", command, default); Assert.Equal("completed", replay.Status);
        Assert.Equal(accepted.JournalId, replay.JournalId);
        Assert.Equal(settings.Revision, new HostSettingsStore(database).Read().Revision);
        Assert.False(Directory.Exists(Path.Combine(fixture.Roots.ExtensionPayloadRoot, "fixture-plugin")));
    }
}
