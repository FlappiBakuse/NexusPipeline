using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Media;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class AndroidCaptureTests
{
    [Theory(DisplayName = "The Frozen Generic Tool Captures Exact Binary Bytes Inside The Original Main Family Before Post And Restore")]
    [InlineData("rgb", true, 2)]
    [InlineData("rgba", false, 6)]
    public async Task CapturesFrozenBytes(
        string mode, bool launch, int color)
    {
        var fixture = new AndroidRuntimeFixture(configuration: true, hooks: true, launch: launch,
            forceClose: false, capture: true, captureMode: mode);
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = await fixture.RunAsync();
            Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
            var source = fixture.Source;
            var state = fixture.State;
            var reader = new ImageCatalogReader(source.Instance, source.Database);
            var item = Assert.Single(reader.ReadPage(new(receipt.Facts.RunId, receipt.Facts.AttemptId, -1, 50)).Items);
            Assert.Equal(RunImageOutcome.Captured, item.Outcome);
            Assert.Equal(3, item.Width);
            Assert.Equal(2, item.Height);
            var indexed = Assert.Single(RunImageIndex.Read(source.Instance, receipt.Facts.RunId, receipt.Facts.AttemptId));
            var path = RunImageIndex.PathFor(source.Instance, Assert.IsType<string>(indexed.RelativePath));
            Assert.Matches(@"a01_01_.+_001\.png$", Path.GetFileName(path));
            var observations = Directory.GetFiles(Path.Combine(fixture.Directory, "observed"), "*.json")
                .Select(path => JsonDocument.Parse(File.ReadAllBytes(path))).ToArray();
            try
            {
                var capture = Assert.Single(observations, document =>
                    document.RootElement.GetProperty("arguments").EnumerateArray().Any(value => value.GetString() == "exec-out"));
                Assert.Equal(new[] { "-s", AndroidRuntimeFixture.Endpoint, "exec-out", "screencap", "-p" },
                    capture.RootElement.GetProperty("arguments").EnumerateArray().Select(value => value.GetString()).ToArray());
                Assert.True(capture.RootElement.GetProperty("processId").GetInt32() > 0);
                if (!launch) Assert.Single(observations);
            }
            finally { foreach (var document in observations) document.Dispose(); }
            using (var png = reader.OpenOriginal(item.Key, item.ResultSha256))
            {
                using var bytes = new MemoryStream();
                png.CopyTo(bytes);
                Assert.Equal(new CapturePngInfo(3, 2, color), BoundedCapturePng.Verify(bytes, allowRgba: true, allowAncillary: false));
            }
            Assert.Equal(File.ReadAllBytes(Path.Combine(fixture.Directory, "fixture-screenshot.png")), File.ReadAllBytes(path));
            Assert.Empty(ExecutionCaptureCodec.Read(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256));
            var startup = Assert.Single(AndroidStartupCodec.Read(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256));
            Assert.Equal(launch ? TargetExecutionOutcome.ControlledReady : TargetExecutionOutcome.Skipped, startup.Outcome);
            Assert.Equal(launch ? "execution_android_controlled_ready" : "execution_android_launch_disabled", startup.ReasonCode);
            Assert.True(File.Exists(fixture.Marker + ".post")); fixture.VerifyOriginal();
            var history = new OperationStateStore(fixture.Source.Instance, new()).ReadAllRevisions(state.Journal.JournalId);
            var bound = JournalCapacityPolicy.Measure(state.Total);
            Assert.True(history.Count <= bound.Revisions);
            Assert.True(history.Sum(value => value.Export().LongLength) <= bound.HistoryBytes);
            var digest = state.Attempt.ExecutionPlan.Sha256;
            var jobs = state.AllJobs.Select(item => (item.JobName, item.SessionId))
                .Concat(TargetJobCodec.Read(state.Latest.Root, state.Total, digest)
                    .Select(item => (item.Binding.JobName, item.Binding.SessionId)))
                .Concat(AndroidControlCodec.Read(state.Latest.Root, state.Total, digest)
                    .Select(item => (item.Binding.JobName, item.Binding.SessionId)))
                .Distinct().ToArray();
            Assert.InRange(jobs.Length, 1, Math.Min(bound.Jobs, launch ? 12 : 6));
            var closures = new JobClosureStore(source.Instance, source.Database, new());
            Assert.All(state.AllJobs, job =>
            {
                var closure = Assert.IsType<FrozenJobClosure>(closures.ReadForExecutionEvidence(state.Journal.JournalId,
                    job.WriterId, job.JobName, job.SessionId, null));
                Assert.NotEmpty(closure.Family);
                Assert.All(closure.Family, member => Assert.Equal(WriterState.Stopped, WriterStopEvidence.ObserveProcess(member)));
            });
            new TargetJobEvidence(source.Instance, source.Database, new(), null).RequireResolved(state.Latest.Root, state.Total, digest, null);
            new AndroidControlEvidence(source.Instance, source.Database, new(), null)
                .RequireStopped(state.Latest.Root, state.Total, digest, Assert.Single(state.Total.Steps).StepId);
        });
    }

    [Theory(DisplayName = "A Failed Or Incomplete Binary Read Never Invents An Image Or Unknown Dimensions")]
    [InlineData("offline")]
    [InlineData("truncated")]
    [InlineData("hang")]
    [InlineData("overflow")]
    [InlineData("compressedTail")]
    public async Task RejectsIncompleteImages(string mode)
    {
        var fixture = new AndroidRuntimeFixture(forceClose: false, capture: true, captureMode: mode);
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = await fixture.RunAsync();
            Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
            var item = Assert.Single(new ImageCatalogReader(fixture.Source.Instance, fixture.Source.Database)
                .ReadPage(new(receipt.Facts.RunId, receipt.Facts.AttemptId, -1, 50)).Items);
            Assert.Equal(RunImageOutcome.Unavailable, item.Outcome); Assert.Null(item.Width); Assert.Null(item.Height);
            Assert.Null(item.ImageSha256);
            Assert.Null(Assert.Single(RunImageIndex.Read(fixture.Source.Instance, receipt.Facts.RunId, receipt.Facts.AttemptId)).RelativePath);
        });
    }

    [Fact(DisplayName = "A Direct Rgba Image Remains Available While Its Reader Holds The Retention Lease")]
    public async Task RetiresPublishedImages()
    {
        var fixture = new AndroidRuntimeFixture(configuration: true, forceClose: false, capture: true, captureMode: "rgba");
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = await fixture.RunAsync(); var source = fixture.Source;
            var records = new ExecutionRecordProjection(source.Instance, source.Database, new(), source.Lease,
                new(source.Instance, source.Database, new()));
            records.OnCommitted(receipt);
            var reader = new ImageCatalogReader(source.Instance, source.Database);
            var image = Assert.Single(reader.ReadPage(new(receipt.Facts.RunId, receipt.Facts.AttemptId, -1, 50)).Items);
            var indexed = Assert.Single(RunImageIndex.Read(source.Instance, image.Key.RunId, image.Key.AttemptId));
            var path = RunImageIndex.PathFor(source.Instance, Assert.IsType<string>(indexed.RelativePath));
            var retirement = new RunRetentionService(source.Instance, source.Database, new(), source.Lease,
                fixture.Base.Resources, fixture.Base.Index);
            using (var open = NotificationAttachment.Open(source.Instance, new RecordAsset(image.Key.RunId,
                image.ImageSha256!, image.SizeBytes!.Value, RecordAssetKind.Screenshot)))
            {
                using var content = Assert.IsType<NotificationAttachment>(open).OpenRead();
                Assert.Equal(new CapturePngInfo(3, 2, 6), BoundedCapturePng.Verify(content, allowRgba: true, allowAncillary: false));
                Assert.Equal(image, Assert.Single(reader.ReadPage(new(image.Key.RunId, image.Key.AttemptId, -1, 50)).Items));
                Assert.Equal("record_retirement_media_in_use", Assert.Throws<IOException>(() =>
                    retirement.RetireImagesPage(Guid.NewGuid(), "generic-image-retirement", receipt.Facts.RunId, "", 128)).Message);
                Assert.True(File.Exists(path));
            }
            Assert.Null(retirement.RetireImagesPage(Guid.NewGuid(), "generic-image-retirement", receipt.Facts.RunId, "", 128));
            Assert.False(File.Exists(path));
            Assert.Equal(RecordContentAvailability.Retired, Assert.Single(reader.ReadPage(new(image.Key.RunId, image.Key.AttemptId, -1, 50)).Items).ContentAvailability);
            Assert.Throws<RetiredContentException>(() => reader.OpenOriginal(image.Key, image.ResultSha256));
            records.OnCommitted(receipt);
            source.Lease.Dispose();
            using var reopened = InstanceLease.Acquire(source.Instance, new());
            var database = NexusStateDatabase.OpenExisting(source.Instance, Path.Combine(source.Root, "generic-image-reopen"),
                new JournalStartupAdmission(source.Instance, new(), null, null, null), null);
            var cold = new ImageCatalogReader(source.Instance, database);
            Assert.Equal(RecordContentAvailability.Retired, Assert.Single(cold.ReadPage(new(image.Key.RunId, image.Key.AttemptId, -1, 50)).Items).ContentAvailability);
            Assert.Throws<RetiredContentException>(() => cold.OpenOriginal(image.Key, image.ResultSha256));
        });
    }

    internal static CaptureSavedEvidence ReadCapture(AndroidRuntimeFixture fixture)
    {
        var state = fixture.State;
        return Assert.Single(new CaptureEvidenceReader(fixture.Source.Instance, fixture.Source.Database, new())
            .ReadMetadata(state.Journal, state.Attempt, state.Total,
                new OperationStateStore(fixture.Source.Instance, new()).ReadAllRevisions(state.Journal.JournalId), null));
    }
}
