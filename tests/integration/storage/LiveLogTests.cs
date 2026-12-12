using NexusPipeline.Platform.Composition;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class LiveLogTests
{
    [Fact]
    public void BatchesOnlyReadyAuthorizedFrames()
    {
        var key = new RunLogKey(Guid.NewGuid(), Guid.NewGuid(), "test", RunLogRole.Main);
        var events = System.Threading.Channels.Channel.CreateUnbounded<LiveLogFrame>();
        var output = new System.Buffers.ArrayBufferWriter<byte>();
        var checks = 0;
        int Write() => NexusPipeline.Host.Control.Http.ExecutionReadControl.WriteReadyFrames(output, key, events.Reader,
            () => { if (++checks > 9) throw new UnauthorizedAccessException(); });
        Assert.Equal(0, Write());
        for (var index = 1; index <= 9; index++)
            Assert.True(events.Writer.TryWrite(new(index, index, "stdout", null, null, [(byte)index], false)));
        Assert.Equal(8, Write());
        Assert.Equal(1, Write());
        Assert.True(events.Writer.TryWrite(new(10, 10, "stdout", null, null, [10], false)));
        Assert.Throws<UnauthorizedAccessException>(() => Write());
        var messages = Encoding.UTF8.GetString(output.WrittenSpan).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(9, messages.Length);
        for (var index = 0; index < messages.Length; index++)
        {
            Assert.StartsWith("data: ", messages[index]);
            using var json = System.Text.Json.JsonDocument.Parse(messages[index][6..]);
            var root = json.RootElement;
            Assert.Equal("frame", root.GetProperty("kind").GetString());
            Assert.Equal("main", root.GetProperty("key").GetProperty("role").GetString());
            Assert.Equal(index + 1, root.GetProperty("data").GetProperty("sequence").GetInt32());
        }
    }

    [Theory(DisplayName = "An Actual Active Hook Tail Cannot Be Read As Main Or Another Attempt")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BindsActiveRoles(bool configuration)
    {
        using var fixture = new ExecutionHooksFixture(configuration, waitPre: true);
        var running = fixture.Consumer.RunNextAsync(default);
        await fixture.Ready("pre");
        var state = fixture.State;
        var key = new RunLogKey(Guid.Parse(state.Attempt.RunId), Guid.Parse(state.Attempt.AttemptId),
            Assert.Single(state.Total.Steps).StepId, RunLogRole.PreHook);
        var reader = new LiveLogReader(fixture.Source.Instance, fixture.Source.Lease);
        var timer = Stopwatch.StartNew(); LiveLogTail tail;
        do { tail = reader.ReadTail(key, 65536); if (tail.Frames.Count != 0) break; await Task.Delay(10); }
        while (timer.Elapsed < TimeSpan.FromSeconds(10));
        Assert.Contains("failed", Encoding.UTF8.GetString(tail.Frames.SelectMany(frame => frame.Bytes).ToArray()));
        Assert.False(tail.IsComplete);
        Assert.Throws<IOException>(() => reader.ReadTail(key with { Role = RunLogRole.Main }, 65536));
        Assert.Throws<IOException>(() => reader.ReadTail(key with { AttemptId = Guid.NewGuid() }, 65536));
        using var subscription = reader.Subscribe(key);
        File.WriteAllBytes(fixture.Marker + ".pre.release", []);
        var receipt = Assert.IsType<AttemptReceipt>(await running.WaitAsync(TimeSpan.FromSeconds(30)));
        await subscription.Events.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Throws<IOException>(() => reader.ReadTail(key, 65536));
        new LogCatalogProjection(fixture.Source.Instance, fixture.Source.Database, new(), fixture.Source.Lease).OnCommitted(receipt);
        var historical = new ExecutionLogReader(fixture.Source.Instance, fixture.Source.Database, new()).ReadTail(key, 65536);
        Assert.True(historical.Description.IsComplete); Assert.Equal(receipt.Facts.AttemptId, historical.Description.Key.AttemptId);
    }

    private static async Task Drain(ProcessOutputCapture capture)
    { await foreach (var _ in capture.Lines.ReadAllAsync()) { } }
}
