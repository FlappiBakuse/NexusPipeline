using NexusPipeline.Core.Media;
using NexusPipeline.Platform.Execution;
using Xunit;

namespace NexusPipeline.WindowsTests;

public sealed class ExecutionLiveMediaTests
{
    [Fact]
    public async Task StepCloseCancelsTheSingleInFlightCaptureAndRevokesTheGrant()
    {
        const string subject = "run-owner";
        var context = new RunMediaContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var media = new ExecutionLiveMedia(context.InstanceId);
        await using var step = media.Register(subject, context, () => { }, async signal =>
        {
            entered.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, signal);
            throw new InvalidOperationException("The capture should have been canceled.");
        }, "pc_game");
        Assert.Throws<UnauthorizedAccessException>(() => media.OpenPreview("another-subject", context));
        await using var preview = media.OpenPreview(subject, context);
        Assert.Equal("pc_game", preview.Source);
        var capture = preview.CaptureAsync(default).AsTask();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var busy = await Assert.ThrowsAsync<InvalidOperationException>(() => preview.CaptureAsync(default).AsTask());
        Assert.Equal("media_capture_in_progress", busy.Message);
        await step.CloseAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => preview.CaptureAsync(default).AsTask());
        Assert.Throws<UnauthorizedAccessException>(() => media.OpenPreview(subject, context));
    }
}
