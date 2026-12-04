using System.Runtime.Versioning;
using NexusPipeline.Platform.Storage.Extensions;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage.Journals;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Core.Settings;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ExtensionPresentationTests
{
    [Fact(DisplayName = "Installed Extension Listings Are Reused Until The Saved Preference Revision Changes")]
    public async Task CachesInstalledListingByRevision()
    {
        using var owner = new ExtensionCatalogFixture();
        var parent = Path.GetDirectoryName(owner.Instance.RuntimeRoot)!;
        var roots = new PayloadApplyRoots(Path.Combine(parent, "host"), Path.Combine(parent, "program-extensions"));
        var runtime = new ExtensionRuntimeLifecycle(owner.Instance, owner.Database, owner.Lease, owner.Contracts,
            roots, owner.Resources, owner.Index, new ExecutionProviderRegistry());
        using var fixture = new InstallRuntimeFixture(savedEnabled: false, catalog: owner, payloadRoots: roots, existingActivator: runtime.Activator);
        await using (runtime)
        {
            _ = await fixture.Session().ApplyAsync(fixture.Prepared, default);
            fixture.Prepared.Dispose(); fixture.Verified.Dispose(); fixture.Root.Dispose();
            var first = runtime.ReadStates();
            Assert.False(Assert.Single(first).DesiredEnabled);
            Assert.Same(first, runtime.ReadStates());
            var settings = new HostSettingsStore(owner.Database);
            var current = settings.Read();
            var change = new HostSettingsChange(current.Revision,
                current.Values with { Extensions = [new("fixture-plugin", true)] });
            settings.Commit(HostSettingsStore.Identity(Guid.NewGuid(), "cache-fixture", change), change, DateTimeOffset.UtcNow);
            var refreshed = runtime.ReadStates();
            Assert.True(Assert.Single(refreshed).DesiredEnabled);
            Assert.Same(refreshed, runtime.ReadStates());
        }
    }

    [Theory(DisplayName = "Presentation Reads Keep Returned Byte Digests And Reject Changed Installation Inventory")]
    [InlineData("manifest")] [InlineData("namespace")] [InlineData("identity")]
    public async Task RejectsChangedPresentation(string change)
    {
        using var fixture = new InstallRuntimeFixture(savedEnabled: false);
        _ = await fixture.Session().ApplyAsync(fixture.Prepared, default);
        fixture.Prepared.Dispose(); fixture.Verified.Dispose(); fixture.Root.Dispose();
        var owner = fixture.Package.Catalog;
        var reader = new ExtensionDetailsReader(owner.Instance, owner.Database, owner.Lease, owner.Contracts, fixture.Roots);
        Assert.Equal("0.5.0", reader.Read("fixture-plugin")!.PackageVersion);
        var path = Path.Combine(fixture.Target, "manifest.json");
        if (change == "namespace") File.WriteAllBytes(Path.Combine(fixture.Target, "unexpected.bin"), [17]);
        else if (change == "identity")
        {
            var bytes = File.ReadAllBytes(path);
            File.Move(path, Path.Combine(fixture.Package.Root, "original-manifest.json")); File.WriteAllBytes(path, bytes);
        }
        else
        {
            var bytes = File.ReadAllBytes(path); bytes[^1] ^= 1; File.WriteAllBytes(path, bytes);
        }
        Assert.Throws<IOException>(() => reader.Read("fixture-plugin"));
    }
}
