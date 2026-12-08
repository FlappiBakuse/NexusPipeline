using System.Diagnostics;
using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Processes;
using Xunit;

namespace NexusPipeline.WindowsTests;

public sealed class PreviewJobTests
{
    [Fact(DisplayName = "Producer Exit Closes Its Non Inherited Domain Handle And Stops Its Real Helper")]
    public async Task StopsOrphanedHelpers()
    {
        var directory = Directory.CreateDirectory(Path.Combine(Root(), "preview-domain-exit-" + Guid.NewGuid().ToString("N"))).FullName;
        var report = Path.Combine(directory, "report.json"); var name = Name();
        var start = new ProcessStartInfo(Fixture()) { WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "preview-domain-owner", report, name }) start.ArgumentList.Add(argument);
        using var owner = Process.Start(start) ?? throw new IOException("fixture_owner_start_failed");
        try
        {
            var creator = ProcessIdentityReader.Read(owner.Id); var clock = Stopwatch.StartNew();
            while (!File.Exists(report) && clock.Elapsed < TimeSpan.FromSeconds(20)) await Task.Delay(20);
            using var document = JsonDocument.Parse(File.ReadAllBytes(report));
            Assert.Equal(name, document.RootElement.GetProperty("jobName").GetString());
            var reported = document.RootElement.GetProperty("creator").Deserialize<ProcessIdentity>()!;
            Assert.Equal((creator.ProcessId, creator.CreatedAtUtc, creator.ImagePath, creator.ImageSha256, creator.UserSid),
                (reported.ProcessId, reported.CreatedAtUtc, reported.ImagePath, reported.ImageSha256, reported.UserSid));
            var child = document.RootElement.GetProperty("child").Deserialize<ProcessIdentity>()!;
            Assert.Equal(WriterState.Running, WriterStopEvidence.ObserveProcess(child));
            Assert.False(OwnedPreviewJob.ObserveStopped(name, owner.SessionId));
            var session = owner.SessionId; owner.Kill(); await owner.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            clock.Restart();
            while (WriterStopEvidence.ObserveProcess(child) != WriterState.Stopped && clock.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(20);
            Assert.Equal(WriterState.Stopped, WriterStopEvidence.ObserveProcess(creator));
            Assert.Equal(WriterState.Stopped, WriterStopEvidence.ObserveProcess(child));
            Assert.True(OwnedPreviewJob.ObserveStopped(name, session));
        }
        finally { if (!owner.HasExited) { owner.Kill(); await owner.WaitForExitAsync(); } }
    }

    private static string Name() => "Local\\NexusWorker-" + Guid.NewGuid().ToString("N");
    private static string Root() => Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT") ?? throw new IOException("fixture_root_missing");
    private static string Fixture() => Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE") ?? throw new IOException("fixture_image_missing");
}
