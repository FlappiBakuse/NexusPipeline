using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ExecutionRuntimeTests
{
    [Theory(DisplayName = "Actual Inbox Consumption Completes Every Native Step And Restores Configuration Before Releasing Ownership")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompletesOwnedSteps(bool configuration)
    {
        using var fixture = new ExecutionRuntimeFixture(configuration); var source = fixture.Source;
        var bytes = File.ReadAllBytes(source.Configuration); var original = PhysicalObjectIdentity.Read(source.Configuration);
        var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
        Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle); Assert.Equal(EngineOutcome.Failed, receipt.Facts.Engine);
        Assert.Equal(BusinessOutcome.Unverified, receipt.Facts.Business); Assert.Equal(RecoveryOutcome.Restored, receipt.Facts.Recovery);
        var state = fixture.State;
        Assert.Equal(JournalPhase.Committed, state.Journal.Phase);
        Assert.All(state.Coverage, item => Assert.Equal(StepCompletionKind.Collected, item.Kind));
        var results = StepResultCodec.Read(state.Latest.Root, state.Total);
        Assert.Equal(state.Total.Steps.Select(step => step.StepId).Order(StringComparer.Ordinal),
            results.Select(result => result.Binding.StepId).Order(StringComparer.Ordinal));
        var reader = new StepEvidenceReader(source.Instance, source.Database, new());
        foreach (var result in results)
        {
            _ = reader.Read(result.Binding, result.Latest.Artifact, collected: true);
            var evidence = StepEvidenceCodec.Read(new RuntimePayloadStore(source.Instance, new()), result.Binding, result.Latest.Artifact);
            Assert.Equal(37, evidence.ExitCode); Assert.NotNull(evidence.Root);
            var manifest = RawOutputCodec.Read(new RuntimePayloadStore(source.Instance, new()), result.Binding, evidence.RawOutput!);
            Assert.NotNull(manifest.StandardOutputEofOffset); Assert.NotNull(manifest.StandardErrorEofOffset); Assert.True(manifest.IsComplete);
        }
        Assert.Equal(bytes, File.ReadAllBytes(source.Configuration)); Assert.Equal(original, PhysicalObjectIdentity.Read(source.Configuration));
        Assert.Equal(fixture.Accepted.JournalId, receipt.JournalId);
        Assert.Equal(fixture.Accepted.Acceptance.OperationId, receipt.OperationId);
        Assert.Equal(receipt, Assert.Single(new AttemptHistoryReader(source.Database, null).ReadPage(new(receipt.Facts.RunId, 0, 50)).Items));
        Assert.Empty(fixture.Base.Index.Current.Isolations);
        Assert.True(fixture.Base.Index.Current.IsReady); Assert.Equal(0, fixture.Base.Inbox.PendingCount);
        Assert.Null(await fixture.Consumer.RunNextAsync(default)); Assert.Null(fixture.Consumer.Queue.FailureCode);
        var capacity = JournalCapacityPolicy.Measure(state.Total);
        var history = new OperationStateStore(source.Instance, new()).ReadAllRevisions(fixture.Accepted.JournalId);
        Assert.True(history.Count <= capacity.Revisions); Assert.True(history.Sum(item => item.Export().LongLength) <= capacity.HistoryBytes);
        Assert.All(history, item => Assert.True(item.Export().LongLength <= capacity.MaximumDocumentBytes));
        var next = fixture.Base.Service.Start(Guid.NewGuid(), ExecutionSequentialFixture.Subject,
            source.Request(new BindingTarget(source.OtherBinding)), DateTimeOffset.UtcNow);
        Assert.True(next.Acceptance.IsNew); Assert.Equal(1, fixture.Base.Inbox.PendingCount);
    }

}
