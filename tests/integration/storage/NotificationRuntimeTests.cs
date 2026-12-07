using System.Runtime.Versioning;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class NotificationRuntimeTests
{
    [Fact]
    public async Task EnqueuedDeliveryWakesAnIdleWorker()
    {
        var sent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sink = new NotificationHttpSink((_, _) =>
        {
            sent.TrySetResult();
            return Task.FromResult(new NotificationSinkReply(200, ""));
        });
        await using var fixture = new SavedTaskFixture();
        await fixture.Save(sink.Address);
        fixture.Runtime.Start();
        fixture.Runtime.EnqueueTaskTest(Guid.NewGuid(), "local:idle-worker", 1, fixture.TaskId, 1);
        await sent.Task.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Single(sink.Requests);
    }
}
