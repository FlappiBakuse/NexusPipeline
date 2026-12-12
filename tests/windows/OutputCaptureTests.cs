using NexusPipeline.Platform.Processes;
using Xunit;

namespace NexusPipeline.WindowsTests;

public sealed class OutputCaptureTests
{
    [Fact(DisplayName = "An Output Deadline After Root Exit Does Not Close Or Stop The Actual Child Writer And Later Stop Supplies Real Eof")]
    public async Task KeepsChildWriters()
    {
        var (directory, fixture, marker) = Inputs();
        using var output = new OwnedProcessOutput(); using var job = new OwnedWorkerJob();
        var capture = new ProcessOutputCapture(output, 8, 32);
        var identity = job.Start(fixture, ["process-output", "child-root", marker], directory, Guid.NewGuid(), Guid.NewGuid(), _ => { }, output);
        Assert.Equal(0, await job.AwaitRootAsync(identity, TimeSpan.FromSeconds(10), default));
        var pending = await capture.DrainAsync(TimeSpan.FromMilliseconds(100));
        Assert.False(pending.IsComplete); Assert.True(pending.DeadlineExceeded);
        Assert.False(pending.StandardOutputEof); Assert.False(capture.Completion.IsCompleted);
        var childId = int.Parse(await File.ReadAllTextAsync(marker + ".child"));
        Assert.Contains(childId, job.ActiveProcessIds());
        Assert.True(await job.StopAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(0u, job.GetAccounting().ActiveProcesses);
        Assert.True((await capture.DrainAsync(TimeSpan.FromSeconds(10))).IsComplete);
        Assert.Equal(new[] { "ready", "root-tail" }, (await ReadAsync(capture)).Select(line => line.Text));
    }

    [Fact]
    public async Task RejectsPipeFailureEvenIfTheSiblingIsStillOpen()
    {
        var (directory, fixture, marker) = Inputs();
        using var output = new OwnedProcessOutput();
        using var job = new OwnedWorkerJob();
        var root = job.Start(fixture, ["process-output", "child-root", marker], directory, Guid.NewGuid(), Guid.NewGuid(), _ => { }, output);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var sibling = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = Task.FromException(new IOException("quota"));
        var error = await Assert.ThrowsAsync<IOException>(() =>
            OwnedProcessOutput.WaitForCommandAsync(job, root, sibling.Task, failed, "output_rejected", deadline.Token));
        Assert.Equal("output_rejected", error.Message);
        Assert.True(await job.StopAsync(TimeSpan.FromSeconds(10)));
    }

    private static async Task<List<ProcessOutputLine>> ReadAsync(ProcessOutputCapture capture)
    {
        var lines = new List<ProcessOutputLine>();
        await foreach (var line in capture.Lines.ReadAllAsync()) lines.Add(line);
        return lines;
    }

    private static (string Directory, string Fixture, string Marker) Inputs()
    {
        var root = Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT") ?? throw new InvalidOperationException("Missing test root");
        var fixture = Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE") ?? throw new InvalidOperationException("Missing fixture");
        var directory = Path.Combine(root, "output-capture-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        return (directory, fixture, Path.Combine(directory, "ready.txt"));
    }
}
