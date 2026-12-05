using System.Runtime.Versioning;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Media;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class WindowRuntimeTests
{
    [Theory(DisplayName = "An Actual Run Archives Its Original Window Before Restoring Configuration")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CapturesFrozenWindow(bool configuration)
    {
        var fixture = new PcStageFixture(configuration: configuration, hooks: false,
            distinctConfiguration: configuration, nativeWindow: true);
        await fixture.ExecuteAsync(async () =>
        {
            var source = fixture.Source;
            var original = File.ReadAllBytes(source.Configuration);
            var identity = PhysicalObjectIdentity.Read(source.Configuration);
            var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
            Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
            Assert.Equal(EngineOutcome.Succeeded, receipt.Facts.Engine);
            Assert.Equal(BusinessOutcome.Succeeded, receipt.Facts.Business);
            var state = fixture.State;
            var captured = ReadCapture(fixture, receipt);
            Assert.Equal("execution_capture_frame_verified", captured.Item.ReasonCode);
            Assert.Empty(ExecutionCaptureCodec.Read(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256));
            var main = Assert.Single(state.Jobs);
            var closure = Assert.IsType<FrozenJobClosure>(new JobClosureStore(source.Instance, source.Database, new())
                .ReadForExecutionEvidence(state.Journal.JournalId, main.WriterId, main.JobName, main.SessionId, null));
            Assert.All(closure.Family, process =>
            {
                Assert.Empty(process.ImageSha256);
                Assert.Equal(WriterState.Stopped, WriterStopEvidence.ObserveProcess(process));
            });
            Assert.Equal(original, File.ReadAllBytes(source.Configuration));
            Assert.Equal(identity, PhysicalObjectIdentity.Read(source.Configuration));
            Assert.Equal(0, fixture.Consumer.PendingReconciliationCount);
            Assert.Equal(receipt, new AttemptReceiptStore(source.Database).Read(receipt.Facts.AttemptId));
        });
    }

    [Fact(DisplayName = "A Launch Disabled Run Archives A Readonly Window While The External Target Stays Alive")]
    public async Task CapturesSkippedTarget()
    {
        var fixture = new PcStageFixture(launch: false, external: true, hooks: false, nativeWindow: true);
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
            Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
            ReadCapture(fixture, receipt);
            var state = fixture.State;
            var stage = Assert.Single(PcStageCodec.Read(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256));
            Assert.Equal(TargetExecutionOutcome.Skipped, stage.Outcome);
            Assert.Empty(TargetJobCodec.Read(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256));
            Assert.True(fixture.GameIsAlive);
        });
    }

    [Fact(DisplayName = "Image History Remains Readable While The Original Direct Png Is Locked")]
    public async Task ReadsImageMetadata()
    {
        var fixture = new PcStageFixture(hooks: false, nativeWindow: true);
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
            var captured = ReadCapture(fixture, receipt);
            var source = fixture.Source;
            var reader = new ImageCatalogReader(source.Instance, source.Database);
            var path = RunImageIndex.PathFor(source.Instance, captured.RelativePath!);
            var key = captured.Item.Key;
            using (var exclusive = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Equal(captured.Item, Assert.Single(reader.ReadPage(new(key.RunId, key.AttemptId, -1, 50)).Items));
                Assert.ThrowsAny<IOException>(() => reader.OpenOriginal(key, captured.Item.ResultSha256));
            }
            using var original = reader.OpenOriginal(key, captured.Item.ResultSha256);
            Assert.Equal(captured.Item.SizeBytes, original.Length);
        });
    }

    private static IndexedRunImage ReadCapture(PcStageFixture fixture, AttemptReceipt receipt)
    {
        var instance = fixture.Source.Instance;
        var captured = Assert.Single(RunImageIndex.Read(instance, receipt.Facts.RunId, receipt.Facts.AttemptId));
        Assert.Equal(RunImageOutcome.Captured, captured.Item.Outcome);
        var path = RunImageIndex.PathFor(instance, Assert.IsType<string>(captured.RelativePath));
        Assert.Matches(@"a01_01_.+_001\.png$", Path.GetFileName(path));
        using var png = RunImageIndex.OpenVerified(instance, captured);
        RgbCapturePng.Verify(png, captured.Item.Width!.Value, captured.Item.Height!.Value);
        Assert.False(File.Exists(Path.Combine(instance.RuntimeRoot, "blobs", "content", captured.Item.ImageSha256 + ".bin")));
        return captured;
    }
}
