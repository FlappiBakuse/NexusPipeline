using System.Text.Json;
using NexusPipeline.Host.Control.Events;
using Xunit;

namespace NexusPipeline.CoreTests;

public sealed class EventFeedTests
{
    [Fact]
    public async Task BroadcastsTheSamePublishedSequenceToAllSubscribers()
    {
        long revision = 0;
        var feed = new ControlEventFeed(Guid.NewGuid(), () => new(Interlocked.Read(ref revision), 0), () => new { revision });
        var initial = JsonSerializer.SerializeToElement(feed.Snapshot());
        var stream = initial.GetProperty("streamId").GetGuid();
        var sequence = initial.GetProperty("sequence").GetInt64();
        using var stopping = new CancellationTokenSource();
        var producer = feed.RunAsync(stopping.Token);
        try
        {
            var first = feed.ObserveChange();
            var second = feed.ObserveChange();
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            Interlocked.Increment(ref revision);
            feed.NotifyChanged();
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));
            var message = Assert.Single(feed.Read(stream, sequence));
            Assert.Equal(sequence + 1, message.Sequence);
            Assert.Equal(message, Assert.Single(feed.Read(stream, sequence)));
            Assert.Empty(feed.Read(stream, message.Sequence));
        }
        finally { await stopping.CancelAsync(); await producer; }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public void SharesCurrentSnapshots(int clients)
    {
        long mutation = 0, recovery = 0;
        var feed = new ControlEventFeed(Guid.NewGuid(), () => new(mutation, recovery), () =>
            new { mutation, recovery });
        var first = JsonSerializer.SerializeToElement(feed.Snapshot());
        var stream = first.GetProperty("streamId").GetGuid();
        var sequence = first.GetProperty("sequence").GetInt64();
        for (var tick = 0; tick < 10; tick++)
            for (var client = 0; client < clients; client++) Assert.Empty(feed.Read(stream, sequence));
        mutation++;
        var changed = Assert.Single(feed.Read(stream, sequence));
        Assert.Equal(sequence + 1, changed.Sequence);
        for (var client = 0; client < clients; client++) Assert.Equal(changed, Assert.Single(feed.Read(stream, sequence)));
        sequence = changed.Sequence;
        recovery++;
        Assert.Equal(sequence + 1, Assert.Single(feed.Read(stream, sequence)).Sequence);
        long progress = 0;
        var progressFeed = new ControlEventFeed(Guid.NewGuid(), () => new(mutation, recovery, progress),
            () => new { mutation, progress });
        AssertProgress();
        for (var tick = 0; tick < 100; tick++) { progress++; AssertProgress(); }
        mutation++; AssertProgress();
        recovery++; AssertProgress();
        void AssertProgress()
        {
            var state = JsonSerializer.SerializeToElement(progressFeed.Snapshot()).GetProperty("state");
            Assert.Equal(progress, state.GetProperty("progress").GetInt64());
            Assert.Equal(mutation, state.GetProperty("mutation").GetInt64());
        }
    }

    [Fact]
    public void PreservesStreamWatermarks()
    {
        long mutation = 0;
        var raced = false;
        var feed = new ControlEventFeed(Guid.NewGuid(), () => new(mutation, 0), () =>
        {
            var value = mutation;
            if (!raced) { mutation++; raced = true; }
            return new { mutation = value };
        });
        var first = JsonSerializer.SerializeToElement(feed.Snapshot());
        var stream = first.GetProperty("streamId").GetGuid();
        Assert.Equal(1, first.GetProperty("state").GetProperty("mutation").GetInt64());
        Assert.Empty(feed.Read(stream, 1));
        Assert.Equal("resync", Assert.Single(feed.Read(Guid.NewGuid(), 1)).Kind);
        for (var index = 0; index < 257; index++) { mutation++; feed.Snapshot(); }
        Assert.Equal("resync", Assert.Single(feed.Read(stream, 1)).Kind);
        var latest = JsonSerializer.SerializeToElement(feed.Snapshot()).GetProperty("sequence").GetInt64();
        Assert.Equal("resync", Assert.Single(feed.Read(stream, latest + 1)).Kind);
        Assert.Empty(feed.Read(stream, latest));
        var changing = false;
        var busy = new ControlEventFeed(Guid.NewGuid(), () => new(mutation, 0), () =>
        {
            var value = mutation;
            if (changing) mutation++;
            return new { mutation = value };
        });
        var stable = JsonSerializer.SerializeToElement(busy.Snapshot());
        var busyStream = stable.GetProperty("streamId").GetGuid();
        changing = true; mutation++;
        var resync = Assert.Single(busy.Read(busyStream, 1));
        Assert.Equal("resync", resync.Kind);
        Assert.Equal(1, resync.Sequence);
        Assert.Throws<IOException>(() => busy.Snapshot());
        changing = false;
        var settled = Assert.Single(busy.Read(busyStream, 1));
        Assert.Equal("state", settled.Kind);
        Assert.Equal(2, settled.Sequence);
        Assert.Contains("\"mutation\":" + mutation, settled.Frame);
    }
}
