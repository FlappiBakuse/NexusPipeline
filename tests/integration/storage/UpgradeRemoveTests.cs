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
    public async Task StartupPreservesUnregisteredBackupAndStagingDirectories()
    {
        using var fixture = new InstallRuntimeFixture(savedEnabled: false);
        await fixture.InstallAsync();
        var owner = fixture.Package.Catalog;
        using var mutation = new SemaphoreSlim(1);
        var intake = new LocalExtensionIntake(owner.Instance, owner.Database, owner.Contracts, fixture.Roots,
            fixture.Runtime, fixture.Installer, (_, _, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(), mutation, default);
        var paths = new[] { fixture.Target + ".bak", fixture.Target + ".staging" };
        var manifest = File.ReadAllBytes(Path.Combine(fixture.Target, "manifest.json"));
        foreach (var path in paths)
        {
            Directory.CreateDirectory(path);
            File.WriteAllBytes(Path.Combine(path, "manifest.json"), manifest);
            File.WriteAllText(Path.Combine(path, "user.txt"), path);
        }

        try
        {
            await fixture.Runtime.StartAsync(default);
            _ = await intake.ScanAsync();
            foreach (var path in paths)
            {
                Assert.Equal(manifest, File.ReadAllBytes(Path.Combine(path, "manifest.json")));
                Assert.Equal(path, File.ReadAllText(Path.Combine(path, "user.txt")));
            }
        }
        finally { await fixture.Runtime.StopAsync(TimeSpan.FromSeconds(10)); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstLocalApprovalIsBoundToTheScannedPackage(bool folder)
    {
        using var fixture = new InstallRuntimeFixture(savedEnabled: false);
        var owner = fixture.Package.Catalog;
        using var package = new BoundPackageFixture("data-specialized",
            manifestEdit: manifest => manifest["extensionId"] = "local-fixture-adapter", catalog: owner);
        var path = Path.Combine(fixture.Roots.ExtensionPayloadRoot, folder ? "local-fixture-adapter" : "LocalFixture.zip");
        if (folder) Directory.Move(package.Deployed, path);
        else File.Copy(package.Archive, path);
        using var mutation = new SemaphoreSlim(1);
        var intake = new LocalExtensionIntake(owner.Instance, owner.Database, owner.Contracts, fixture.Roots,
            fixture.Runtime, fixture.Installer, (_, _, _) => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException(), mutation, default);
        const string subject = "local:operator";
        var shown = Assert.Single((await intake.ScanAsync()).Items);
        Assert.Equal("pendingApproval", shown.State);
        Assert.Empty(fixture.Runtime.ReadStates());
        if (folder) File.WriteAllText(Path.Combine(path, "adapter", "main.js"), "return { changed: true };");
        else
        {
            using var changed = new BoundPackageFixture("data-specialized",
                manifestEdit: manifest => manifest["extensionId"] = "local-fixture-adapter",
                payloadEdit: root => File.WriteAllText(Path.Combine(root, "adapter", "main.js"), "return { changed: true };"),
                catalog: owner);
            File.Copy(changed.Archive, path, overwrite: true);
        }
        var failure = await Assert.ThrowsAsync<IOException>(() => intake.EnableAsync(shown.CandidateId, Guid.NewGuid(), subject));
        Assert.Equal("extension_local_candidate_changed", failure.Message);
        Assert.Empty(fixture.Runtime.ReadStates());

        try
        {
            var rescanned = Assert.Single((await intake.ScanAsync()).Items);
            Assert.Equal("pendingApproval", rescanned.State);
            Assert.NotEqual(shown.CandidateId, rescanned.CandidateId);
            var operation = Guid.NewGuid();
            var approved = await intake.EnableAsync(rescanned.CandidateId, operation, subject);
            Assert.Equal("installed", approved.Status);
            var active = Assert.Single(fixture.Runtime.ReadStates());
            Assert.True(active.IsInstalled && active.DesiredEnabled);
            Assert.NotNull(active.ActivationId);
            Assert.Equal(approved, await intake.EnableAsync(rescanned.CandidateId, operation, subject));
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
