using System.Diagnostics;
using System.Text.Json;
using NexusPipeline.Platform.Networking;
using NexusPipeline.Platform.Processes;
using Xunit;

namespace NexusPipeline.WindowsTests;

public sealed class DesktopStartTests
{
    [Fact(DisplayName = "A Desktop Root Can Be Bound While Suspended And Executes Only After Backend Publication")]
    public async Task StartsAfterPublication()
    {
        var (directory, fixture, marker) = Inputs();
        using var job = new OwnedWorkerJob();
        using var release = new ManualResetEventSlim();
        var registered = new TaskCompletionSource<OwnedWorkerIdentity>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launch = Task.Run(() => job.StartDesktop(fixture, [marker, "backend-ready"], directory, Guid.NewGuid(), Guid.NewGuid(), identity =>
        { registered.TrySetResult(identity); release.Wait(); }, null));
        try
        {
            var identity = await registered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using (var binding = new NativeClientBinding(identity.ProcessId)) Assert.True(binding.IsLive);
            await Task.Delay(200);
            Assert.False(File.Exists(marker));
            release.Set();
            Assert.Equal(identity, await launch.WaitAsync(TimeSpan.FromSeconds(15)));
            await AwaitMarker(marker);
            using var document = JsonDocument.Parse(File.ReadAllBytes(marker));
            Assert.Equal(identity.ProcessId, document.RootElement.GetProperty("processId").GetInt32());
            Assert.Equal("backend-ready", document.RootElement.GetProperty("nonce").GetString());
        }
        finally
        {
            release.Set();
            await launch.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(await job.StopAsync(TimeSpan.FromSeconds(10)));
        }
    }

    private static (string Directory, string Fixture, string Marker) Inputs()
    {
        var root = Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT") ?? throw new InvalidOperationException();
        var fixture = Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE") ?? throw new InvalidOperationException();
        var directory = Path.Combine(root, "desktop-start-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return (directory, fixture, Path.Combine(directory, "ready.json"));
    }

    private static async Task AwaitMarker(string path)
    {
        var watch = Stopwatch.StartNew();
        while (!File.Exists(path) && watch.Elapsed < TimeSpan.FromSeconds(15)) await Task.Delay(20);
        Assert.True(File.Exists(path));
    }
}
