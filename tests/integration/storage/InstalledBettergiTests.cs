using System.Runtime.Versioning;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Extensions;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class InstalledBettergiTests
{
    [Fact(DisplayName = "Formal Installed Adapter Uses The Frozen Configuration Through Actual Inbox Process Collection And Finish")]
    public async Task RunsInstalledAdapter()
    {
        await using var fixture = new InstalledBettergiFixture(); await fixture.InstallAsync();
        var selection = fixture.Selection();
        var discovery = await fixture.Adapters.DiscoverAsync(InstalledBettergiFixture.Subject, selection, default, null);
        var task = Assert.Single(discovery.Tasks); Assert.Equal("bettergi:mail", task.TaskId); Assert.True(task.IsRetrySafe);
        var proposal = await fixture.Adapters.ProposeConfigurationAsync(InstalledBettergiFixture.Subject, selection with { OperationId = Guid.NewGuid() }, default, null);
        Assert.Single(proposal.Patches);
        Assert.Equal(1, new ProfileSnapshotService.Revisions(fixture.Source.Instance, fixture.Source.Database, new()).Read(fixture.Address)!.Revision);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Adapters.ObserveAsync(new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "step", new string('a', 64)), default).AsTask());
        var accepted = fixture.Start(Guid.NewGuid());
        var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
        Assert.Equal(EngineOutcome.Failed, receipt.Facts.Engine); Assert.Equal(BusinessOutcome.Failed, receipt.Facts.Business);
        Assert.Equal(RecoveryOutcome.Restored, receipt.Facts.Recovery);
        var state = AttemptWriterState.Read(fixture.Source.Instance, fixture.Source.Database, new(), accepted.JournalId);
        var step = Assert.Single(state.Total.Steps); Assert.Equal("process", step.EngineKind); Assert.Null(step.Provider);
        Assert.Equal(1, Assert.Single(step.Adapter!.Resources).Revision);
        var evidence = Assert.Single(StepResultCodec.Read(state.Latest.Root, state.Total));
        var blobs = new RuntimePayloadStore(fixture.Source.Instance, new());
        var document = StepEvidenceCodec.Read(blobs, evidence.Binding, evidence.Latest.Artifact);
        Assert.NotNull(document.TaskAdapter);
        var observed = AdapterObservationCodec.Read(blobs, evidence.Binding, document.RawOutput!, step, document.TaskAdapter!, 0, null);
        Assert.Equal(AdapterObservationState.Failed, Assert.Single(observed.Observations).State);
        Assert.Equal("bettergi:mail", Assert.Single(observed.ProposedRetry));
        var report = new ExecutionRunReport(fixture.Source.Instance, fixture.Source.Database, new())
            .ReadReport(receipt.Facts.RunId, receipt.Facts.AttemptId);
        var taskReport = Assert.Single(Assert.Single(report.Steps).Tasks);
        Assert.Equal(task.TaskId, taskReport.TaskId);
        Assert.Equal("failed", taskReport.State);
        Assert.Equal(Assert.Single(observed.Observations).ReasonCode, taskReport.ReasonCode);
        Assert.Equal(2, new ProfileSnapshotService.Revisions(fixture.Source.Instance, fixture.Source.Database, new()).Read(fixture.Address)!.Revision);
        _ = new StepEvidenceReader(fixture.Source.Instance, fixture.Source.Database, new()).Read(evidence.Binding, evidence.Latest.Artifact, true);
        Assert.True(fixture.Execution.Index.Current.IsReady); Assert.Equal(0, fixture.Consumer.Queue.PendingReconciliationCount);
        fixture.Inputs.VerifyUnchanged();
    }

}
