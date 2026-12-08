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
