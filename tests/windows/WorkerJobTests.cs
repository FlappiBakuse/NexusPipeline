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
    [Fact(DisplayName = "Worker Executes Only After Durable Registration And Stops Only Its Owned Job")]
    public async Task RequiresDurableRegistration()
    {
        var root = Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT") ?? throw new InvalidOperationException("Missing external test root");
        var fixture = Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE") ?? throw new InvalidOperationException("Missing built fixture");
        var directory = Path.Combine(root, "owned-writer-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var ready = Path.Combine(directory, "ready.json");
        var unrelatedReady = Path.Combine(directory, "unrelated.json");
        var nonce = "中文\\\"quoted\\tail\\";
        using var foreign = Process.Start(new ProcessStartInfo(fixture)
        {
            ArgumentList = { unrelatedReady, "foreign" }, UseShellExecute = false, CreateNoWindow = true
        })!;
        try
        {
            using var job = new OwnedWorkerJob();
            var instance = Guid.NewGuid();
            var attempt = Guid.NewGuid();
            var receipt = Path.Combine(directory, "registration.json");
            var identity = job.Start(fixture, [ready, nonce], directory, instance, attempt, observed =>
            {
                Assert.False(File.Exists(ready));
                using var stream = new FileStream(receipt, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                stream.Write(JsonSerializer.SerializeToUtf8Bytes(observed));
                stream.Flush(flushToDisk: true);
            }, null);
            await AwaitFileAsync(ready);
            using var output = JsonDocument.Parse(File.ReadAllBytes(ready));
            Assert.Equal(identity.ProcessId, output.RootElement.GetProperty("processId").GetInt32());
            Assert.Equal(nonce, output.RootElement.GetProperty("nonce").GetString());
            Assert.Equal(instance, identity.InstanceId);
            Assert.Equal(attempt, identity.AttemptId);
            Assert.Contains(identity.ProcessId, job.ActiveProcessIds());
            Assert.DoesNotContain(foreign.Id, job.ActiveProcessIds());
            using var worker = Process.GetProcessById(identity.ProcessId);
            _ = worker.Handle;
            Assert.True(await job.StopAsync(TimeSpan.FromSeconds(10)));
            Assert.True(worker.HasExited);
            Assert.False(foreign.HasExited);
        }
        finally
        {
            if (!foreign.HasExited) foreign.Kill();
            await foreign.WaitForExitAsync();
        }
    }

    [Fact(DisplayName = "Failed Registration Never Allows The Suspended Worker To Write")]
    public async Task RejectsFailedRegistration()
    {
        var root = Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT") ?? throw new InvalidOperationException("Missing external test root");
        var fixture = Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE") ?? throw new InvalidOperationException("Missing built fixture");
        var ready = Path.Combine(root, "must-not-be-created-" + Guid.NewGuid().ToString("N"));
        using var job = new OwnedWorkerJob();
        OwnedWorkerIdentity? original = null;
        Assert.Throws<IOException>(() => job.Start(fixture, [ready, "nonce"], root,
            Guid.NewGuid(), Guid.NewGuid(), identity =>
            {
                original = identity;
                throw new IOException("Controlled durable registration failure");
            }, null));
        var actual = Assert.IsType<OwnedWorkerIdentity>(original);
        var process = new ProcessIdentity(actual.ProcessId, actual.CreatedAtUtc, actual.ImagePath, actual.ImageSha256, actual.UserSid, actual.IsElevated);
        var elapsed = Stopwatch.StartNew();
        while (WriterStopEvidence.ObserveProcess(process) != WriterState.Stopped && elapsed.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(10);
        Assert.Equal(WriterState.Stopped, WriterStopEvidence.ObserveProcess(process));
        using var retained = OpenProcess(0x101000, false, actual.ProcessId);
        Assert.False(retained.IsInvalid);
        Assert.True(GetProcessTimes(retained, out var created, out _, out _, out _));
        Assert.Equal(actual.CreatedAtUtc, DateTime.FromFileTimeUtc(created));
        Assert.True(job.ContainsProcessHandle(retained));
        Assert.Equal(0U, WaitForSingleObject(retained, 0));
        Assert.True(await job.StopAsync(TimeSpan.FromSeconds(10)));
        Assert.False(File.Exists(ready));
    }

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
