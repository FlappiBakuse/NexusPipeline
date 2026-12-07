using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class MuMuDiscoveryTests
{
    [Fact(DisplayName = "Preparing Discovery Does Not Start A Manager Or Allocate An Attempt")]
    public void PreparesWithoutEffects()
    {
        using var fixture = new MuMuDiscoveryFixture();
        var before = fixture.Base.Counts();
        var blobs = Directory.GetFiles(Path.Combine(fixture.Base.Source.Instance.RuntimeRoot, "blobs"), "*", SearchOption.AllDirectories).Length;
        using var discovery = fixture.Prepare();
        Assert.False(File.Exists(fixture.Marker + ".started"));
        Assert.Equal(before, fixture.Base.Counts());
        Assert.Equal(blobs, Directory.GetFiles(Path.Combine(fixture.Base.Source.Instance.RuntimeRoot, "blobs"), "*", SearchOption.AllDirectories).Length);
        Assert.Throws<IOException>(() => discovery.Use("127.0.0.1:16384", discovery.ReadManager(), _ => true));
    }

    [Theory(DisplayName = "Readonly Info Has An Independent Opaque Mapping Only After The Real Whole Job And Pipes Have Stopped")]
    [InlineData("127.0.0.1:16384")]
    [InlineData("localhost:16384")]
    public async Task MapsStoppedDiscovery(string endpoint)
    {
        using var fixture = new MuMuDiscoveryFixture();
        var before = fixture.Base.Counts();
        using var discovery = fixture.Prepare(endpoint);
        var manager = discovery.ReadManager();
        await discovery.DiscoverAsync(TimeSpan.FromSeconds(15), default);
        discovery.Use(endpoint, manager, mapping =>
        {
            Assert.Equal(3, mapping.Index); Assert.Equal(endpoint, mapping.Endpoint); Assert.Equal(manager.Sha256, mapping.ManagerImageSha256);
            AssertExited(fixture.Marker + ".started");
            AssertExited(fixture.Marker + ".child");
            return true;
        });
        using var next = fixture.Base.Resources.TryAcquire(Guid.NewGuid(), TargetResourceKeys.Android(endpoint, ResourceClaimMode.Mutation)).Lease;
        Assert.NotNull(next); Assert.Equal(before, fixture.Base.Counts());
    }

    [Theory(DisplayName = "Failed Or Ambiguous Actual Info Never Becomes A Mapping Or An Attempt")]
    [InlineData("duplicate")]
    [InlineData("malformed")]
    [InlineData("nonzero")]
    [InlineData("overflow")]
    [InlineData("timeout")]
    public async Task RejectsAmbiguousDiscovery(string mode)
    {
        using var fixture = new MuMuDiscoveryFixture(mode);
        var before = fixture.Base.Counts();
        using var discovery = fixture.Prepare();
        var error = await Record.ExceptionAsync(() => discovery.DiscoverAsync(
            mode == "timeout" ? TimeSpan.FromMilliseconds(250) : TimeSpan.FromSeconds(15), default));
        if (mode == "malformed") Assert.IsType<JsonException>(error);
        else Assert.IsType<IOException>(error);
        Assert.Throws<IOException>(() => discovery.Use("127.0.0.1:16384", discovery.ReadManager(), _ => true));
        if (File.Exists(fixture.Marker + ".started")) AssertExited(fixture.Marker + ".started");
        if (File.Exists(fixture.Marker + ".child")) AssertExited(fixture.Marker + ".child");
        Assert.Equal(before, fixture.Base.Counts());
    }

    private static void AssertExited(string marker)
    {
        var pid = int.Parse(File.ReadAllText(marker), System.Globalization.CultureInfo.InvariantCulture);
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return; }
        using (process) Assert.True(process.HasExited);
    }

    [Fact(DisplayName = "A Discovery Reservation Conflicts With Device Control Even Through An Endpoint Alias")]
    public void ReservesDeviceAliases()
    {
        using var fixture = new MuMuDiscoveryFixture();
        using (var discovery = fixture.Prepare())
        {
            var conflict = fixture.Base.Resources.TryAcquire(Guid.NewGuid(),
                TargetResourceKeys.Android("localhost:16384", ResourceClaimMode.Mutation));
            Assert.Null(conflict.Lease); Assert.Equal(ResourceLeaseDenial.Conflict, conflict.Denial);
        }
        using var next = fixture.Base.Resources.TryAcquire(Guid.NewGuid(),
            TargetResourceKeys.Android("localhost:16384", ResourceClaimMode.Mutation)).Lease;
        Assert.NotNull(next);
    }

    [Fact(DisplayName = "Mapping Consumption Requires The Exact Frozen Manager And Endpoint")]
    public async Task BindsFrozenManager()
    {
        using var fixture = new MuMuDiscoveryFixture();
        using var discovery = fixture.Prepare();
        await discovery.DiscoverAsync(TimeSpan.FromSeconds(15), default);
        var manager = discovery.ReadManager();
        Assert.Throws<IOException>(() => discovery.Use("localhost:16384", manager, _ => true));
        var changed = discovery.ReadManager() with { Sha256 = new string('a', 64) };
        Assert.Throws<IOException>(() => discovery.Use("127.0.0.1:16384", changed, _ => true));
        Assert.Throws<IOException>(() => discovery.Use("127.0.0.1:16385", manager, _ => true));
        discovery.Use("127.0.0.1:16384", manager, mapping => { Assert.Equal(3, mapping.Index); return true; });
    }
}
