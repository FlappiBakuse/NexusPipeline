using System.Diagnostics;
using System.Runtime.Versioning;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ProviderLauncherTests
{
    [Fact]
    public async Task KeepsLauncherAndPackageUntilProcessExits()
    {
        await using var fixture = await ProviderRuntimeFixture.CreateAsync("terminal-after-launcher", launcher: true);
        var receipt = await fixture.RunAsync();
        Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
        Assert.True(File.Exists(fixture.LauncherMarker));
        Assert.Equal(1, fixture.Registry.RetainedCount);

        var admission = fixture.Base.Resources.TryAcquire(Guid.NewGuid(),
            [new("extension:provider-fixture", ResourceClaimMode.Mutation)]);
        using var unexpected = admission.Lease;
        Assert.Equal(ResourceLeaseDenial.Conflict, admission.Denial);

        File.WriteAllText(fixture.LauncherRelease, "release");
        var timeout = Stopwatch.StartNew();
        while (fixture.Registry.RetainedCount != 0 && timeout.Elapsed < TimeSpan.FromSeconds(15))
            await Task.Delay(20);
        Assert.Equal(0, fixture.Registry.RetainedCount);
    }

    [Fact]
    public async Task CancellationReleasesLauncher()
    {
        await using var fixture = await ProviderRuntimeFixture.CreateAsync("wait", launcher: true);
        var running = fixture.RunAsync();
        await fixture.ReadyAsync();
        fixture.Cancel();
        var receipt = await running;
        Assert.Equal(LifecycleOutcome.Cancelled, receipt.Facts.Lifecycle);
        Assert.Equal(BusinessOutcome.Unverified, receipt.Facts.Business);
        Assert.Equal(0, fixture.Registry.RetainedCount);
    }
}
