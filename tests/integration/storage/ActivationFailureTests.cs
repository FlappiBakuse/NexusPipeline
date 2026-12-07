using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ActivationFailureTests
{
    [Fact]
    public async Task RestoresFailedUpgrade()
    {
        using var fixture = new InstallRuntimeFixture(managedMode: "repeat");
        try
        {
            await fixture.InstallAsync();
            var original = fixture.ReadInstalled()!.Metadata;
            var root = PhysicalObjectIdentity.Read(fixture.Target);
            using var next = UpgradeRemoveTests.SignedNext(fixture, "0.6.0", edit: directory =>
            {
                File.Copy(Environment.GetEnvironmentVariable("NEXUS_MANAGED_EXTENSION_FIXTURE_DLL")!,
                    Path.Combine(directory, "entry.dll"), overwrite: true);
                var output = Path.Combine(fixture.ActivationDirectory, "failed");
                Directory.CreateDirectory(output);
                File.WriteAllBytes(Path.Combine(directory, "activation-input.json"),
                    JsonSerializer.SerializeToUtf8Bytes(new { Directory = output, Nonce = Guid.NewGuid().ToString("N"), Mode = "throw" }));
            }, manifest: value => value["managed"]!["entryType"] = "Controlled.ManagedExtension");
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                UpgradeRemoveTests.ChangeAsync(fixture, PayloadAction.Upgrade, next));
            Assert.Equal("controlled_activation_failure", failure.Message);
            Assert.Equal(original, fixture.ReadInstalled()!.Metadata);
            Assert.Equal(root, PhysicalObjectIdentity.Read(fixture.Target));
            Assert.False(Directory.Exists(fixture.Target + ".bak"));
            Assert.NotNull(Assert.Single(fixture.Runtime.ReadStates()).ActivationId);
            Assert.Equal(ExtensionApplyOutcome.OriginalRestored,
                ExtensionInstallService.ReadReceipt(fixture.Package.Catalog.Database, next.OperationId).Outcome);
        }
        finally { await fixture.Runtime.StopAsync(TimeSpan.FromSeconds(10)); }
    }

    [Fact]
    public async Task RecoversBackupOnStartup()
    {
        using var fixture = new InstallRuntimeFixture(savedEnabled: false);
        await fixture.InstallAsync();
        var original = fixture.ReadInstalled()!.Metadata;
        var id = fixture.Request.ExtensionId;
        var staging = AtomicDirectorySwap.StagingPath(fixture.Roots.ExtensionPayloadRoot, id);
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "manifest.json"), "interrupted candidate");
        AtomicDirectorySwap.Swap(fixture.Roots.ExtensionPayloadRoot, id, remove: false);
        Assert.True(Directory.Exists(fixture.Target + ".bak"));

        await fixture.Runtime.StartAsync(default);
        Assert.Equal(original, fixture.ReadInstalled()!.Metadata);
        Assert.Equal(fixture.Package.ManifestBytes, File.ReadAllBytes(Path.Combine(fixture.Target, "manifest.json")));
        Assert.False(Directory.Exists(fixture.Target + ".bak"));
        Assert.False(Directory.Exists(staging));
    }
}
