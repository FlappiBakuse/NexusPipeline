using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class QueueRuntimeTests
{
    [Fact(DisplayName = "An Actual Startup Queue Keeps Its Identity Through Resource Conflict And Starts Only Once")]
    public async Task KeepsStartupIdentity()
    {
        using var fixture = new ScheduleNativeFixture(); Enable(fixture);
        var store = new StartupQueueStore(fixture.Source.Instance, fixture.Source.Database, fixture.Source.Lease, fixture.Base.Resources, TimeProvider.System);
        var batch = store.Commit(); var occurrence = Assert.Single(batch.Occurrences);
        Assert.Equal(occurrence, Assert.Single(store.Commit().Occurrences));
        using var preview = fixture.Base.Service.DryRun(fixture.Source.Request(new QueueTarget(fixture.Source.QueueId)), DateTimeOffset.UtcNow);
        var claims = ExecutionPlanResources.Claims((preview.ReadPlan() ?? throw new InvalidOperationException()).ReadWire());
        var conflicting = claims.First(claim => claim.Mode == ResourceClaimMode.Mutation && claim.ResourceKey.StartsWith("automation:", StringComparison.Ordinal));
        using var blocker = Assert.IsType<ResourceOperationLease>(fixture.Base.Resources.TryAcquire(Guid.NewGuid(), [conflicting]).Lease);
        var dispatch = new StartupQueueDispatch(fixture.Source.Instance, fixture.Source.Database, fixture.Source.Lease, store, fixture.Base.Service, TimeProvider.System);
        dispatch.Tick(default, true, null);
        Assert.Equal(0, fixture.Base.Inbox.PendingCount); Assert.Equal(occurrence, Assert.Single(store.ReadWaiting(64)).Occurrence);
        var firstPreparedAt = fixture.Source.Lease.RunBudgets.PreparedAt(occurrence.RunId);
        Assert.NotNull(firstPreparedAt);
        blocker.Dispose(); dispatch.Tick(default, true, null);
        Assert.Equal(1, fixture.Base.Inbox.PendingCount);
        Assert.Equal(firstPreparedAt, fixture.Source.Lease.RunBudgets.PreparedAt(occurrence.RunId));
        var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
        Assert.Equal(occurrence.RunId, receipt.Facts.RunId); fixture.RequireActualClosure(occurrence.StartOperationId);
        dispatch.Tick(default, true, null); Assert.Empty(store.ReadWaiting(64)); Assert.Null(await fixture.Consumer.RunNextAsync(default));
        Assert.Equal(1, fixture.Count("startup_queue WHERE generation IS NULL")); Assert.Equal(1, fixture.Count("journal_writer_job_roots"));
    }

    private static void Enable(ScheduleNativeFixture fixture)
    {
        var catalog = fixture.Source.Definitions.Read();
        var change = new AutomationChanges(catalog.Revision, [], [], [], [], [catalog.Queues.Single() with { RunOnStartup = true }], [], []);
        fixture.Source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "startup-fixture", change), change, DateTimeOffset.UtcNow);
    }
}
