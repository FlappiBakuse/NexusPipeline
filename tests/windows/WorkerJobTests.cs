using System.Diagnostics;
using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Processes;
using Xunit;

namespace NexusPipeline.WindowsTests;

public sealed class WorkerJobTests
{
    [Theory]
    [InlineData("exit")]
    [InlineData("cancel")]
    [InlineData("timeout")]
    public async Task DrainsGrandchildAfterRootExit(string ending)
    {
        var directory = Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!;
        var fixture = Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE")!;
        var marker = Path.Combine(directory, "job-family-" + Guid.NewGuid().ToString("N"));
        using var job = new OwnedWorkerJob(kernelIdentityOnly: true);
        var root = job.Start(fixture, ["process-output", "family-root", marker], directory,
            Guid.NewGuid(), Guid.NewGuid(), _ => { }, null);
        Assert.Equal(0, await job.AwaitRootAsync(root, TimeSpan.FromSeconds(10), default));
        await AwaitFileAsync(marker);
        var originalLength = new FileInfo(marker).Length;
        using var activityDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (new FileInfo(marker).Length <= originalLength) await Task.Delay(10, activityDeadline.Token);
        Assert.Equal(3u, job.GetAccounting().TotalProcesses);
        Assert.NotEmpty(job.ActiveProcessIds());

        if (ending == "exit")
        {
            var empty = job.AwaitEmptyFamilyAsync(activityDeadline.Token);
            Assert.False(empty.IsCompleted);
            File.WriteAllText(marker + ".release", "exit");
            await empty;
        }
        else
        {
            using var cancellation = new CancellationTokenSource();
            var empty = job.AwaitEmptyFamilyAsync(cancellation.Token);
            if (ending == "cancel") cancellation.Cancel();
            else cancellation.CancelAfter(TimeSpan.FromMilliseconds(100));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => empty);
            Assert.True(await job.StopAsync(TimeSpan.FromSeconds(10)));
        }

        Assert.Equal(0u, job.GetAccounting().ActiveProcesses);
        Assert.Empty(job.ActiveProcessIds());
        var stoppedLength = new FileInfo(marker).Length;
        await Task.Delay(100);
        Assert.Equal(stoppedLength, new FileInfo(marker).Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RegistrationObservesSuspendedWorkerInItsJob(bool redirect)
    {
        var directory = Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!;
        var fixture = Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE")!;
        var marker = Path.Combine(directory, "job-registration-" + Guid.NewGuid().ToString("N"));
        using var job = new OwnedWorkerJob(kernelIdentityOnly: true);
        using var output = redirect ? new OwnedProcessOutput() : null;
        var root = job.Start(fixture, ["process-output", "family-root", marker], directory, Guid.NewGuid(), Guid.NewGuid(), _ =>
        {
            Assert.Equal(1u, job.GetAccounting().ActiveProcesses);
            Assert.False(File.Exists(marker));
        }, output);
        Assert.Equal(0, await job.AwaitRootAsync(root, TimeSpan.FromSeconds(10), default));
        await AwaitFileAsync(marker);
        File.WriteAllText(marker + ".release", "exit");
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await job.AwaitEmptyFamilyAsync(deadline.Token);
        Assert.Empty(job.ActiveProcessIds());
    }

    private static async Task AwaitFileAsync(string path)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(15))
        {
            if (File.Exists(path)) return;
            await Task.Delay(20);
        }
        throw new TimeoutException("Owned fixture did not report readiness");
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);
}
