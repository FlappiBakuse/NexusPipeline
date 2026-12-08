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
