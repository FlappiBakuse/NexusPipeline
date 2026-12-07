using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class OperationBoundaryTests
{
    [Fact(DisplayName = "Real Removal Reports Its Own Committed Outcome And Keeps The Earlier Installation Historical")]
    public async Task PreservesRemovalOutcome()
    {
        using var fixture = new InstallRuntimeFixture();
        await fixture.InstallAsync();
        var owner = fixture.Package.Catalog;
        var queries = new ExtensionQueryService(owner.Instance, owner.Lease, owner.Database, owner.Contracts, fixture.Roots);
        var original = queries.Read(fixture.OperationId, "local")!;
        Assert.Equal(ExtensionApplyOutcome.Installed, original.Outcome);
        Assert.NotNull(original.HistoricalActivationId);
        var operation = Guid.NewGuid();
        await fixture.Installer.RunAsync(operation, "local", new(PayloadAction.Remove, "fixture-plugin", 1,
            new NexusPipeline.Platform.Settings.HostSettingsStore(owner.Database).Read().Revision, null, null), default);
        var removed = queries.Read(operation, "local")!;
        Assert.Equal(ExtensionApplyOutcome.Removed, removed.Outcome);
        Assert.Equal(2, removed.ResultInstalledRevision);
        Assert.False(removed.ResultIsInstalled);
        Assert.Equal(original, queries.Read(fixture.OperationId, "local"));
        Assert.False(fixture.Activator.IsPublished("fixture-plugin", original.HistoricalActivationId!.Value));
        Assert.False(Directory.Exists(fixture.Target));
    }

}
