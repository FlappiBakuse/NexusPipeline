using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ProviderRuntimeTests
{
    [Fact(DisplayName = "Accepted Cancellation Stops The Actual Provider Without Inventing A Terminal Or Business Fact")]
    public async Task CancelsActualProvider()
    {
        await using var fixture = await ProviderRuntimeFixture.CreateAsync("wait");
        var running = fixture.RunAsync(); await fixture.ReadyAsync(); fixture.Cancel(); var receipt = await running;
        Assert.Equal(LifecycleOutcome.Cancelled, receipt.Facts.Lifecycle);
        Assert.Equal(BusinessOutcome.Unverified, receipt.Facts.Business);
        Assert.Empty(ProviderTerminalCodec.Read(fixture.State.Latest.Root, fixture.State.Total));
        var job = Assert.Single(fixture.State.Steps);
        var closure = new JobClosureStore(fixture.Source.Instance, fixture.Source.Database, new())
            .ReadForExecutionEvidence(fixture.Accepted.JournalId, job.WriterId, job.JobName, job.SessionId, null);
        Assert.NotNull(closure); Assert.True(closure.WasExecuted);
        Assert.All(closure.Family, member => Assert.Equal(WriterState.Stopped, WriterStopEvidence.ObserveProcess(member)));
        Assert.Empty(new OperationRecoveryStore(fixture.Source.Database).ReadActiveSnapshot().Isolations);
    }

}
