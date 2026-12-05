using NexusPipeline.Core.Records;
using Xunit;

namespace NexusPipeline.CoreTests;

public sealed class LiveLogTests
{
    private static RunLogKey Key => new(Guid.NewGuid(), Guid.NewGuid(), "main", global::NexusPipeline.Core.Records.RunLogRole.Main);

    [Fact(DisplayName = "Live Tail Keeps Only Bounded Bytes And Frames With Original Offsets And File Epochs")]
    public void BoundsTailStorage()
    {
        var feed = new LiveLogFeed(Key);
        for (var index = 0; index < 80; index++) feed.Publish(index * 4096L, "file", new byte[4096], index / 40, index * 4096L);
        var tail = feed.ReadTail(65536);
        Assert.True(tail.PrefixOmitted); Assert.Equal(65536, tail.Frames.Sum(frame => frame.Bytes.Length));
        Assert.Equal(80, tail.LastSequence); Assert.Equal(80 * 4096, tail.ObservedEnd);
        Assert.All(tail.Frames, frame => { Assert.Equal("file", frame.Source); Assert.Equal(1, frame.FileSourceId); });
        var last = Assert.Single(feed.ReadTail(17).Frames);
        Assert.Equal(17, last.Bytes.Length); Assert.Equal(80 * 4096 - 17, last.ObservedOffset);
        Assert.Equal(last.ObservedOffset, last.FileOffset); Assert.True(last.GapBefore);
    }

    [Fact(DisplayName = "A Slow Subscriber Disconnects With An Explicit Gap Without Blocking The Other Reader")]
    public void DisconnectsSlowReaders()
    {
        var feed = new LiveLogFeed(Key);
        using var slow = feed.Subscribe(null); using var fast = feed.Subscribe(null);
        for (var index = 0; index < 100; index++)
        {
            feed.Publish(index, "stdout", [(byte)index], default, default);
            Assert.True(fast.Events.TryRead(out var current)); Assert.Equal(index + 1, current.Sequence);
        }
        Assert.Equal("run_log_subscription_gap", slow.FailureCode);
        var queued = 0; while (slow.Events.TryRead(out _)) queued++;
        Assert.Equal(8, queued); Assert.Null(fast.FailureCode);
        Assert.Equal(100, feed.ReadTail(65536).LastSequence);
    }

    [Fact(DisplayName = "Live Copies Cannot Mutate The Producer Tail Or Another Subscriber And Offsets Cannot Regress")]
    public void OwnsSubscriberBytes()
    {
        var feed = new LiveLogFeed(Key);
        using var first = feed.Subscribe(null); using var second = feed.Subscribe(null);
        var bytes = new byte[] { 1, 2, 3 }; feed.Publish(4, "stderr", bytes, default, default); bytes[0] = 9;
        Assert.True(first.Events.TryRead(out var one)); Assert.True(one.GapBefore); one.Bytes[0] = 8;
        Assert.True(second.Events.TryRead(out var two)); Assert.Equal(1, two.Bytes[0]);
        var tail = feed.ReadTail(65536); tail.Frames[0].Bytes[0] = 7;
        Assert.Equal(1, feed.ReadTail(65536).Frames[0].Bytes[0]);
        Assert.Throws<ArgumentException>(() => feed.Publish(5, "stdout", [1], default, default));
        Assert.Throws<ArgumentException>(() => feed.Publish(7, "stdout", [1], 1, default));
    }

    [Fact(DisplayName = "Subscription Limits And Completion Release Each Admission Exactly Once")]
    public void ReleasesSubscriptionClaims()
    {
        var feed = new LiveLogFeed(Key); var released = 0;
        var subscriptions = Enumerable.Range(0, 8).Select(_ => feed.Subscribe(() => released++)).ToArray();
        Assert.Throws<IOException>(() => feed.Subscribe(null));
        subscriptions[0].Dispose(); subscriptions[0].Dispose(); Assert.Equal(1, released);
        using var replacement = feed.Subscribe(() => released++);
        feed.Complete(true, null); feed.Complete(false, "ignored");
        Assert.True(feed.ReadTail(65536).IsComplete); Assert.Equal(9, released);
        foreach (var item in subscriptions) item.Dispose(); replacement.Dispose(); Assert.Equal(9, released);
        using var finished = feed.Subscribe(() => released++);
        Assert.True(finished.InitialTail.IsComplete);
        Assert.True(finished.Events.Completion.IsCompletedSuccessfully);
        finished.Dispose(); Assert.Equal(10, released);
    }
}
