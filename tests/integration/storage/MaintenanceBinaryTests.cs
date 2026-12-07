using NexusPipeline.Platform.Storage;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class MaintenanceBinaryTests
{
    [Fact(DisplayName = "The Actual Helper Exits With A Failure Code While The Parent Stop Signal Is Still Pending")]
    public async Task RejectsUnconfirmedParentStop()
    {
        using var fixture = new MaintenanceBinaryFixture();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        var old = fixture.Start();
        Assert.False(string.IsNullOrEmpty(await old.StandardOutput.ReadLineAsync(deadline.Token)));
        using (var parentExit = new MaintenanceParentExit(old))
        {
            await parentExit.Attached.WaitAsync(deadline.Token);
            using var client = new HttpClient { BaseAddress = fixture.Address, Timeout = TimeSpan.FromSeconds(30) };
            using var response = await client.PostAsync($"control/v1/maintenance/operations/{fixture.OperationId:D}/start", null, deadline.Token);
            Assert.Equal(202, (int)response.StatusCode);
            using var helper = await fixture.AwaitHelperAsync(deadline.Token);
            await parentExit.ExitPending.WaitAsync(deadline.Token);
            Assert.False(MaintenanceParentExit.IsSignaled(old));
            await helper.WaitForExitAsync(deadline.Token);
            Assert.False(MaintenanceParentExit.IsSignaled(old));

            Assert.Equal("original", File.ReadAllText(Path.Combine(fixture.Target, "README.md")));
            Assert.Equal(HostUpdateState.Starting, fixture.Update.State);
            Assert.Equal(13, helper.ExitCode);
        }
        await old.WaitForExitAsync(deadline.Token);
        Assert.Equal(0, old.ExitCode);
    }

    [Fact(DisplayName = "A Candidate That Rejects Its Startup Restores And Restarts The Original Payload")]
    public Task RestoresFailedCandidate() => VerifyRestorationAsync();

    [Fact]
    public async Task RestoresPublishedPayload()
    {
        using var inputs = new PublishedUpdateInputs();
        await VerifyRestorationAsync(inputs);
        inputs.VerifyUnchanged();
    }

    [Fact(DisplayName = "Current Backend Assemblies Restore Within An Isolated Derived Full Runtime Payload")]
    public async Task RestoresDerivedPayload()
    {
        using var inputs = new PublishedUpdateInputs(deriveRuntime: true);
        await VerifyRestorationAsync(inputs);
        inputs.VerifyUnchanged();
    }

    private static async Task VerifyRestorationAsync(PublishedUpdateInputs? published = null)
    {
        using var fixture = new MaintenanceBinaryFixture(failCandidateStartup: true, published: published);
        using var deadline = new CancellationTokenSource(published is null ? TimeSpan.FromSeconds(90) : TimeSpan.FromMinutes(15));
        var old = fixture.Start();
        Assert.False(string.IsNullOrEmpty(await old.StandardOutput.ReadLineAsync(deadline.Token)));
        using var client = new HttpClient { BaseAddress = fixture.Address, Timeout = TimeSpan.FromSeconds(30) };
        using var response = await client.PostAsync($"control/v1/maintenance/operations/{fixture.OperationId:D}/start", null, deadline.Token);
        Assert.Equal(202, (int)response.StatusCode);
        using var helper = await fixture.AwaitHelperAsync(deadline.Token);
        await old.WaitForExitAsync(deadline.Token);
        Assert.Equal(0, old.ExitCode);
        await helper.WaitForExitAsync(deadline.Token);
        Assert.Equal(0, helper.ExitCode);
        using var successor = fixture.ObserveSuccessor(old.Id);
        using var restoredClient = new HttpClient { BaseAddress = fixture.Address, Timeout = TimeSpan.FromSeconds(2) };
        await RequireReadyAsync(restoredClient, deadline.Token);
        Assert.False(successor.HasExited, "Restored Host exited before HTTP readiness");
        using var restoredOperation = await restoredClient.GetAsync($"control/v1/maintenance/operations/{fixture.OperationId:D}", deadline.Token);
        Assert.Equal(200, (int)restoredOperation.StatusCode);
        using var restoredOutcome = JsonDocument.Parse(await restoredOperation.Content.ReadAsStringAsync(deadline.Token));
        Assert.Equal("originalRestored", restoredOutcome.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(HostUpdateState.Completed, fixture.Update.State);
        Assert.Equal(HostUpdateOutcome.OriginalRestored, fixture.Update.Outcome);
        if (published is null) Assert.Equal("original", File.ReadAllText(Path.Combine(fixture.Target, "README.md")));
        else published.VerifyPayload(fixture.Target);
        Assert.NotEqual(old.Id, successor.Id);
        fixture.TrackCandidate(successor.Id);
        Assert.Equal(fixture.HostPath, ProcessIdentityReader.Read(successor.Id).ImagePath);
    }

    [Fact(DisplayName = "Actual Host Pending Start Transfers To The Helper And Commits The Verified Candidate")]
    public Task CommitsPreparedCandidate() => VerifyUpdateAsync(false);

    [Fact(DisplayName = "A Pending Next Startup Update Runs Before Scheduled Work And Commits The Actual Candidate")]
    public Task ConsumesStartupUpdate() => VerifyUpdateAsync(true);

    [Fact]
    public Task ConsumesDeferredStartup() => VerifyUpdateAsync(true, startupFailure: true);

    [Fact(DisplayName = "Actual Owned Electron Maintenance Restarts The Candidate With The Frozen Visible Settings Window")]
    public Task RestartsOwnedDesktop() => VerifyUpdateAsync(false, true);

    [Fact]
    public async Task AppliesPublishedArchive()
    {
        using var inputs = new PublishedUpdateInputs();
        await VerifyUpdateAsync(false, published: inputs);
        inputs.VerifyUnchanged();
    }

    private static async Task VerifyUpdateAsync(bool nextStartup, bool desktop = false, bool startupFailure = false,
        PublishedUpdateInputs? published = null)
    {
        using var fixture = new MaintenanceBinaryFixture(timing: nextStartup ? HostUpdateTiming.NextStartup : HostUpdateTiming.Now,
            desktop: desktop, acceptPending: !startupFailure, hostVersion: startupFailure ? "0.18.1" : "0.18.0", published: published);
        if (startupFailure) await StartupDeferral.PrepareAsync(fixture);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(published is not null ? 900 : desktop ? 300 : 90));
        var old = fixture.Start();
        var line = await old.StandardOutput.ReadLineAsync(deadline.Token);
        Assert.False(string.IsNullOrEmpty(line), old.HasExited ? await fixture.HostErrors : "Host not ready");
        using var ready = JsonDocument.Parse(line!);
        Assert.Equal(old.Id, ready.RootElement.GetProperty("processId").GetInt32());
        using var oldDesktop = desktop ? await MaintenanceDesktopObservation.WaitAsync(fixture, old.Id, false, deadline.Token) : null;
        using var client = new HttpClient { BaseAddress = fixture.Address, Timeout = TimeSpan.FromSeconds(published is null ? 20 : 30) };
        var path = $"control/v1/maintenance/operations/{fixture.OperationId:D}";
        if (!nextStartup)
        {
            using var before = await client.GetAsync(path, deadline.Token);
            Assert.Equal(200, (int)before.StatusCode);
            var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            using var started = await client.PostAsync(path + "/start", null, deadline.Token);
            var startMilliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                Assert.True((int)started.StatusCode == 202,
                "Maintenance start: " + (int)started.StatusCode + " " + await started.Content.ReadAsStringAsync(deadline.Token));
            if (published is not null) Assert.True(startMilliseconds < 30000, "Start exceeds browser deadline");
        }
        using var helper = await fixture.AwaitHelperAsync(deadline.Token);
        using (var oldExit = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token))
        {
            oldExit.CancelAfter(TimeSpan.FromSeconds(published is null ? 40 : 900));
            await old.WaitForExitAsync(oldExit.Token);
        }
        Assert.Equal(0, old.ExitCode);
        if (oldDesktop is not null) await oldDesktop.Process.WaitForExitAsync(deadline.Token);
        await helper.WaitForExitAsync(deadline.Token);
        Assert.True(helper.ExitCode == 0, "Maintenance exit stage: " + helper.ExitCode);
        using var candidateClient = new HttpClient { BaseAddress = fixture.Address, Timeout = TimeSpan.FromSeconds(2) };
        await RequireReadyAsync(candidateClient, deadline.Token);
        using var completed = await candidateClient.GetAsync(path, deadline.Token);
        Assert.Equal(200, (int)completed.StatusCode);
        using var operation = JsonDocument.Parse(await completed.Content.ReadAsStringAsync(deadline.Token));
        Assert.Equal("updated", operation.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(HostUpdateState.Completed, fixture.Update.State);
        Assert.Equal(HostUpdateOutcome.Updated, fixture.Update.Outcome);
        if (published is null) Assert.Equal("candidate", File.ReadAllText(Path.Combine(fixture.Target, "README.md")));
        else published.VerifyPayload(fixture.Target);
        using var successor = fixture.ObserveSuccessor(old.Id);
        Assert.NotEqual(old.Id, successor.Id);
        fixture.TrackCandidate(successor.Id);
        if (oldDesktop is not null) await VerifySuccessorAsync(fixture, oldDesktop, successor.Id, deadline.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoresInterruptedExchangeAtStartup(bool hostDisplaced)
    {
        using var fixture = new MaintenanceBinaryFixture();
        var updates = new UpdateOperations(fixture.Database);
        var before = fixture.Update;
        var starting = before with { HandoffId = Guid.NewGuid(), State = HostUpdateState.Starting };
        var marker = Path.Combine(fixture.Instance.RuntimeRoot, "keep.txt");
        File.WriteAllText(marker, "runtime");
        using (var lease = InstanceLease.Acquire(fixture.Instance, new()))
        {
            updates.Change(fixture.OperationId, before, starting);
            var staging = HostPayloadExchange.Staging(fixture.Target, starting);
            var backup = staging[..^".staging".Length] + ".bak";
            Directory.CreateDirectory(backup);
            File.Replace(Path.Combine(staging, "README.md"), Path.Combine(fixture.Target, "README.md"), Path.Combine(backup, "README.md"));
            Directory.Move(Path.Combine(fixture.Target, "resources"), Path.Combine(backup, "resources"));
            if (hostDisplaced)
            {
                Directory.Move(Path.Combine(staging, "resources"), Path.Combine(fixture.Target, "resources"));
                File.Replace(Path.Combine(staging, ApplicationTree.HostEntry), fixture.HostPath, Path.Combine(backup, ApplicationTree.HostEntry));
            }
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var host = fixture.Start();
        if (hostDisplaced)
        {
            await host.WaitForExitAsync(deadline.Token);
            Assert.True(host.ExitCode == 0, await fixture.HostErrors);
        }
        using var client = new HttpClient { BaseAddress = fixture.Address, Timeout = TimeSpan.FromSeconds(2) };
        await RequireReadyAsync(client, deadline.Token);
        Assert.Equal("original", File.ReadAllText(Path.Combine(fixture.Target, "README.md")));
        Assert.Equal("runtime", File.ReadAllText(marker));
        Assert.Equal(HostUpdateOutcome.OriginalRestored, fixture.Update.Outcome);
        Assert.Empty(Directory.EnumerateDirectories(fixture.Target, ".nexus-update-*.bak"));
        Assert.Empty(Directory.EnumerateDirectories(fixture.Target, ".nexus-update-*.staging"));
    }

    private static async Task RequireReadyAsync(HttpClient client, CancellationToken cancellation)
    {
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            try
            {
                using var response = await client.GetAsync("control/v1/capabilities", cancellation);
                Assert.Equal(200, (int)response.StatusCode);
                return;
            }
            catch (HttpRequestException) { await Task.Delay(100, cancellation); }
            catch (TaskCanceledException) when (!cancellation.IsCancellationRequested) { }
        }
    }

    private static async Task VerifySuccessorAsync(MaintenanceBinaryFixture fixture, MaintenanceDesktopObservation old,
        int candidateId, CancellationToken cancellation)
    {
        using var successor = await MaintenanceDesktopObservation.WaitAsync(fixture, candidateId, true, cancellation);
        Assert.NotEqual(old.Identity.ProcessId, successor.Identity.ProcessId);
        Assert.True(old.Process.HasExited);
        var source = fixture.Update;
        Assert.Equal(new UpdateWindowIntent(UpdateWindowMode.Desktop, true, "/settings"), source.Window);
        File.WriteAllBytes(Path.Combine(fixture.Root, "desktop-handoff.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            oldDesktop = new { old.Identity, old.Window, old.Bootstrap },
            candidateDesktop = new { successor.Identity, successor.Window, successor.Bootstrap }, source.Window,
            scope = "Real Electron windows are shown only after the source bridge verifies its signed session; old owned family stopped before replacement."
        }));
    }

}
