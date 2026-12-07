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
public sealed class OperationQueryTests
{
    [Fact(DisplayName = "Extension History Pages Only The Current Subject And Keeps Persisted Action And Outcome")]
    public async Task PagesOwnedHistory()
    {
        await using var fixture = new PackageServiceFixture();
        var catalog = await fixture.Service.RefreshAsync("local", ExtensionStoreChannel.Stable, default);
        var id = Guid.NewGuid(); _ = await fixture.Service.ApplyAsync(id, "local", fixture.Command(catalog), default);
        await fixture.WaitCompletedAsync(id); var owner = fixture.Package.Catalog;
        IExtensionOperationQueries query = new ExtensionQueryService(owner.Instance, owner.Lease, owner.Database,
            owner.Contracts, fixture.Roots);
        var page = query.List("local", 0, 1);
        var item = Assert.Single(page.Items);
        Assert.Equal(id, item.OperationId); Assert.Equal("fixture-plugin", item.ExtensionId);
        Assert.Equal(ExtensionApplyAction.Install, item.Action); Assert.Equal("completed", item.Status);
        Assert.Equal(ExtensionApplyOutcome.Installed, item.Outcome); Assert.Null(page.NextOffset);
        Assert.Empty(query.List("another-subject", 0, 20).Items);
        Assert.Throws<ArgumentException>(() => query.List("local", 0, 51));
    }
    [Theory(DisplayName = "The Original Completed Installation Outcome Is Owned By Its Subject And Its Activation Is Historical")]
    [InlineData(false)] [InlineData(true)]
    public async Task BindsHistoricalOutcomes(bool enabled)
    {
        await using var fixture = new PackageServiceFixture(enabled);
        await fixture.Runtime.StartAsync(default);
        var catalog = await fixture.Service.RefreshAsync("local", ExtensionStoreChannel.Stable, default);
        var id = Guid.NewGuid(); _ = await fixture.Service.ApplyAsync(id, "local", fixture.Command(catalog), default);
        await fixture.WaitCompletedAsync(id); var owner = fixture.Package.Catalog;
        IExtensionOperationQueries query = new ExtensionQueryService(owner.Instance, owner.Lease, owner.Database,
            owner.Contracts, fixture.Roots);
        var result = query.Read(id, "local")!;
        Assert.Equal(ExtensionApplyOutcome.Installed, result.Outcome); Assert.Equal(JournalPhase.Committed, result.Phase);
        Assert.Equal(1, result.ResultInstalledRevision); Assert.True(result.ResultIsInstalled);
        Assert.Equal(enabled, result.HistoricalActivationId.HasValue);
        Assert.Null(query.Read(id, "different-subject")); Assert.Null(query.Read(Guid.NewGuid(), "local"));
        await fixture.Runtime.StopAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(result, query.Read(id, "local")); Assert.All(fixture.Runtime.ReadStates(), state => Assert.Null(state.ActivationId));
    }



    private sealed class FailAfterAcceptance : IPayloadPersistenceObserver
    {
        internal Guid JournalId;
        public void Reached(PayloadPersistencePoint point, Guid journalId, long revision, JournalPhase phase)
        {
            if (point != PayloadPersistencePoint.AcceptanceCommitted) return;
            JournalId = journalId; throw new IOException("fixture_after_actual_acceptance_commit");
        }
    }
}
