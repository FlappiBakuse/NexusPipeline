using System.Runtime.Versioning;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage.Recovery;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class UpgradeRemoveTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreservesUpgradePreference(bool enabled)
    {
        using var fixture = new InstallRuntimeFixture(savedEnabled: enabled);
        try
        {
            var first = await fixture.InstallAsync();
            using var next = SignedNext(fixture, "0.6.0");
            var upgraded = await ChangeAsync(fixture, PayloadAction.Upgrade, next);
            Assert.Equal(ExtensionApplyOutcome.Installed, upgraded.Outcome);
            Assert.Equal(2, upgraded.Revision);
            var active = Assert.Single(fixture.Runtime.ReadStates());
            Assert.Equal(enabled, active.DesiredEnabled);
            Assert.Equal(enabled, active.ActivationId.HasValue);
            Assert.Equal("0.6.0", active.PackageVersion);
            if (enabled) Assert.NotEqual(first.ActivationId, active.ActivationId);
            var removed = await ChangeAsync(fixture, PayloadAction.Remove, null);
            Assert.Equal(ExtensionApplyOutcome.Removed, removed.Outcome);
            Assert.Equal(3, removed.Revision);
            Assert.False(Directory.Exists(fixture.Target));
            Assert.False(Directory.Exists(fixture.Target + ".bak"));
            var tombstone = Assert.Single(fixture.Runtime.ReadStates());
            Assert.False(tombstone.IsInstalled);
            Assert.Equal(enabled, tombstone.DesiredEnabled);
            Assert.Null(tombstone.ActivationId);
        }
        finally { await fixture.Runtime.StopAsync(TimeSpan.FromSeconds(10)); }
    }

    [Fact]
    public async Task RejectsStableReplacement()
    {
        using var fixture = new InstallRuntimeFixture(savedEnabled: false);
        await fixture.InstallAsync();
        using var next = SignedNext(fixture, "0.5.0");
        var failure = await Assert.ThrowsAsync<ExtensionApplyException>(() => ChangeAsync(fixture, PayloadAction.Upgrade, next));
        Assert.Equal("extension_same_version_content_changed", failure.ReasonCode);
        Assert.Equal(1, fixture.ReadInstalled()!.Metadata.Revision);
    }

    [Fact]
    public async Task RefreshesDevelopVersions()
    {
        using var fixture = new InstallRuntimeFixture(savedEnabled: false, channel: ExtensionStoreChannel.Develop);
        await fixture.InstallAsync();
        using var next = SignedNext(fixture, "0.5.0", ExtensionStoreChannel.Develop);
        var upgraded = await ChangeAsync(fixture, PayloadAction.Upgrade, next, ExtensionStoreChannel.Develop);
        Assert.Equal(2, upgraded.Revision);
        Assert.Equal(next.AcceptedEntry.ArtifactSha256, fixture.ReadInstalled()!.Metadata.Package.ArchiveSha256);
    }

    internal static BoundPackageFixture SignedNext(InstallRuntimeFixture fixture, string version,
        ExtensionStoreChannel channel = ExtensionStoreChannel.Stable, Action<string>? edit = null,
        Action<System.Text.Json.Nodes.JsonObject>? manifest = null)
    {
        var package = new BoundPackageFixture(manifest is null ? "data-specialized" : "managed-code", manifestEdit: value =>
            {
                value["packageVersion"] = version;
                manifest?.Invoke(value);
            }, payloadEdit: directory =>
            {
                File.WriteAllText(Path.Combine(directory, "README.md"), "Updated candidate");
                edit?.Invoke(directory);
            }, catalog: fixture.Package.Catalog, channel: channel);
        package.Publish(2, entry =>
        {
            entry["packageVersion"] = version;
            entry["artifact"]!["url"] = new Uri(ExtensionCatalogFixture.Artifacts, $"v{version}/FixturePlugin.zip").AbsoluteUri;
        });
        return package;
    }

    internal static Task<ExtensionApplyReceipt> ChangeAsync(InstallRuntimeFixture fixture, PayloadAction action,
        BoundPackageFixture? package, ExtensionStoreChannel channel = ExtensionStoreChannel.Stable)
    {
        var owner = fixture.Package.Catalog;
        var catalog = package is null ? null : owner.Store.ReadCached(channel);
        return fixture.Installer.RunAsync(package?.OperationId ?? Guid.NewGuid(), "local",
            new(action, fixture.Request.ExtensionId, fixture.ReadInstalled()!.Metadata.Revision,
                new HostSettingsStore(owner.Database).Read().Revision, catalog?.Identity, catalog?.Entries.Single()),
            default, bundleArchive: package?.Archive);
    }
}
