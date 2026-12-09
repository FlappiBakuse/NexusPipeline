using System.Diagnostics;
using System.Runtime.Versioning;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Media;
using NexusPipeline.Platform.Execution;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class LiveMediaTests
{
    [Theory(DisplayName = "Running Window Previews Create No Png Files And Close Before The Original Final Capture And Restore")]
    [InlineData(3)]
    public async Task ScopesRunningPreviews(int frames)
    {
        var fixture = new PcStageFixture(configuration: true, distinctConfiguration: true,
            hooks: false, mainWait: true, nativeWindow: true, captureFrames: frames);
        await fixture.ExecuteAsync(async () =>
        {
            var state = fixture.State;
            var context = new RunMediaContext(fixture.Source.Instance.InstanceId,
                Guid.Parse(state.Attempt.RunId), Guid.Parse(state.Attempt.AttemptId));
            Assert.Throws<UnauthorizedAccessException>(() => fixture.LiveMedia.OpenPreview(
                PcStageFixture.Subject, context));
            var original = File.ReadAllBytes(fixture.Source.Configuration);
            var running = fixture.Consumer.RunNextAsync(default);
            try
            {
                await fixture.AwaitMainAsync();
                await using var preview = await OpenAsync(fixture, context);
                Assert.Throws<UnauthorizedAccessException>(() => fixture.LiveMedia.OpenPreview("caller-supplied-other-subject", context));
                Assert.Throws<UnauthorizedAccessException>(() => fixture.LiveMedia.OpenPreview(
                    PcStageFixture.Subject, new(context.InstanceId, context.RunId, Guid.NewGuid())));
                DateTimeOffset? captured = null;
                for (var frame = 0; frame < 4; frame++)
                {
                    var image = await preview.CaptureAsync(default);
                    Assert.True(image.Width > 0 && image.Height is > 0 and <= 360);
                    Assert.True(image.SizeBytes >= 33 && (captured is null || image.CapturedAt >= captured));
                    captured = image.CapturedAt;
                }
                Assert.Empty(Directory.EnumerateFiles(fixture.Source.Instance.RuntimeRoot, "*.png", SearchOption.AllDirectories));
                Assert.False(running.IsCompleted);
                await preview.DisposeAsync();
                await Assert.ThrowsAsync<UnauthorizedAccessException>(() => preview.CaptureAsync(default).AsTask());
                File.WriteAllText(fixture.HookMarker + ".main.release", "release");
                var receipt = Assert.IsType<AttemptReceipt>(await running.WaitAsync(TimeSpan.FromSeconds(45)));
                Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
                Assert.Equal(original, File.ReadAllBytes(fixture.Source.Configuration));
                Assert.Throws<UnauthorizedAccessException>(() => fixture.LiveMedia.OpenPreview(
                    PcStageFixture.Subject, context));
                Assert.Equal(0, fixture.Consumer.Queue.PendingReconciliationCount);
            }
            finally
            {
                File.WriteAllText(fixture.HookMarker + ".main.release", "release");
                await running.WaitAsync(TimeSpan.FromSeconds(45));
            }
        });
    }

    private static async Task<ExecutionLivePreview> OpenAsync(
        PcStageFixture fixture, RunMediaContext context)
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try { return fixture.LiveMedia.OpenPreview(PcStageFixture.Subject, context); }
            catch (UnauthorizedAccessException) when (clock.Elapsed < TimeSpan.FromSeconds(10)) { await Task.Delay(20); }
        }
    }
}
