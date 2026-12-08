using System.Diagnostics;
using System.Text;
using System.IO.Pipes;
using System.Globalization;
using NexusPipeline.Platform.Processes;
using Xunit;

namespace NexusPipeline.WindowsTests;

public sealed class ProcessOutputTests
{
    [Fact(DisplayName = "Waiting Cancellation And Deadline Never Claim An Exit Or Stop The Still Owned Writer")]
    public async Task PreservesOwnedWriters()
    {
        var (directory, fixture, marker) = Inputs();
        using var output = new OwnedProcessOutput();
        using var job = new OwnedWorkerJob();
        using var stdout = new StreamReader(output.StandardOutput); using var stderr = new StreamReader(output.StandardError);
        var readOut = stdout.ReadToEndAsync(); var readError = stderr.ReadToEndAsync();
        var identity = job.Start(fixture, ["process-output", "wait", marker], directory,
            Guid.NewGuid(), Guid.NewGuid(), _ => { }, output);
        var readiness = Stopwatch.StartNew();
        while (!File.Exists(marker + ".output-ready") && readiness.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(10);
        Assert.True(File.Exists(marker + ".output-ready"));
        Assert.Null(await job.AwaitRootAsync(identity, TimeSpan.FromMilliseconds(100), default));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => job.AwaitRootAsync(identity, TimeSpan.FromSeconds(10), cancellation.Token));
        Assert.Contains(identity.ProcessId, job.ActiveProcessIds()); Assert.False(readOut.IsCompleted);
        Assert.True(await job.StopAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(1, await job.AwaitRootAsync(identity, TimeSpan.FromSeconds(1), default));
        Assert.Equal("ready\n", await readOut.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("", await readError.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    private static (string Directory, string Fixture, string Marker) Inputs()
    {
        var root = Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT") ?? throw new InvalidOperationException("Missing test root");
        var fixture = Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE") ?? throw new InvalidOperationException("Missing fixture");
        var directory = Path.Combine(root, "native-output-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(directory);
        return (directory, fixture, Path.Combine(directory, "ready.txt"));
    }
}
