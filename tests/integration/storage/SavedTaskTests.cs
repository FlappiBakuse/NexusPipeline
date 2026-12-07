using System.Runtime.Versioning;
using NexusPipeline.Platform.Notifications;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class SavedTaskTests
{
    private const string Subject = "local:saved-test";

    [Fact]
    public async Task ReadsSavedResultAndReplaysWithoutResending()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        await using var fixture = new SavedTaskFixture();
        await fixture.Save(sink.Address, enabled: false);
        var id = Guid.NewGuid();
        Assert.True(fixture.Runtime.EnqueueTaskTest(id, Subject, 1, fixture.TaskId, 1).IsNew);
        Assert.Equal("queued", fixture.Runtime.ReadTaskTestResult(id, Subject)?.State);
        Assert.Null(fixture.Runtime.ReadTaskTestResult(id, "another-subject"));
        Assert.True((await fixture.Runtime.RunPassAsync(default)).Progress);
        Assert.Equal("succeeded", fixture.Runtime.ReadTaskTestResult(id, Subject)?.State);
        Assert.False(fixture.Runtime.EnqueueTaskTest(id, Subject, 1, fixture.TaskId, 1).IsNew);
        await fixture.Runtime.RunPassAsync(default);
        Assert.Single(sink.Requests);
    }

    [Fact]
    public async Task RecoversSendingAsUnknownWithoutDispatch()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        await using var fixture = new SavedTaskFixture();
        await fixture.Save(sink.Address);
        var id = Guid.NewGuid();
        fixture.Runtime.EnqueueTaskTest(id, Subject, 1, fixture.TaskId, 1);
        var queue = new NotificationDeliveryService(fixture.Base.Source.Database);
        var pending = queue.Next() ?? throw new IOException("fixture_delivery_missing");
        Assert.NotNull(queue.Claim(pending.Id, DateTimeOffset.UtcNow));
        Assert.Equal("sending", fixture.Runtime.ReadTaskTestResult(id, Subject)?.State);
        fixture.Runtime.InitializeStartup();
        Assert.Equal("unknown", fixture.Runtime.ReadTaskTestResult(id, Subject)?.State);
        Assert.Equal((false, (DateTimeOffset?)null), await fixture.Runtime.RunPassAsync(default));
        Assert.Empty(sink.Requests);
    }

    [Fact]
    public async Task RetriesExplicitRateLimitOnlyAtItsDueTime()
    {
        var clock = new Clock();
        var requests = 0;
        await using var sink = new NotificationHttpSink((_, _) =>
            Task.FromResult(new NotificationSinkReply(Interlocked.Increment(ref requests) == 1 ? 429 : 200, "")));
        await using var fixture = new SavedTaskFixture(clock);
        await fixture.Save(sink.Address);
        var id = Guid.NewGuid();
        fixture.Runtime.EnqueueTaskTest(id, Subject, 1, fixture.TaskId, 1);
        Assert.True((await fixture.Runtime.RunPassAsync(default)).Progress);
        var due = clock.Now.AddSeconds(15);
        clock.Now = due.AddTicks(-1);
        Assert.Equal((false, (DateTimeOffset?)due), await fixture.Runtime.RunPassAsync(default));
        Assert.Single(sink.Requests);
        clock.Now = due;
        Assert.True((await fixture.Runtime.RunPassAsync(default)).Progress);
        Assert.Equal("succeeded", fixture.Runtime.ReadTaskTestResult(id, Subject)?.State);
        Assert.Equal(2, sink.Requests.Count);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = new(2026, 12, 7, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
