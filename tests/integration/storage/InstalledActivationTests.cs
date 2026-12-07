using System.Runtime.Versioning;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class InstalledActivationTests
{
    [Theory]
    [InlineData("trusted")]
    [InlineData("revoked")]
    [InlineData("unprovisioned")]
    public async Task ReadsCommittedInstallationsAfterRestart(string trustState)
    {
        using var fixture = new InstallRuntimeFixture(managedMode: "repeat");
        await fixture.InstallAsync();
        var owner = fixture.Package.Catalog;
        var saved = fixture.ReadInstalled()!.Metadata;
        await fixture.Runtime.DisposeAsync();
        owner.Lease.Dispose();
        using var lease = InstanceLease.Acquire(owner.Instance, owner.Contracts);
        var reopened = NexusStateDatabase.OpenCurrent(owner.Instance, lease);
        using var revoked = new CatalogSigningKey();
        var trust = trustState switch
        {
            "unprovisioned" => null,
            "revoked" => new ExtensionReleaseTrust(new Dictionary<string, byte[]>
                { ["fixture-only"] = revoked.ExportSubjectPublicKeyInfo() }, ExtensionCatalogFixture.MetadataRoot,
                [ExtensionCatalogFixture.Artifacts], 1, 1),
            _ => fixture.Package.ReleaseTrust()
        };
        await using var runtime = new ExtensionRuntimeLifecycle(owner.Instance, reopened, lease, owner.Contracts, fixture.Roots,
            owner.Resources, owner.Index, new(), trust);
        runtime.ConfigurePorts(new(null, null, null, null, null, null, null, null, null, null));
        await runtime.StartAsync(default);
        var state = Assert.Single(runtime.ReadStates());
        Assert.Equal(saved, ExtensionInstalledRows.Read(reopened, saved.ExtensionId)!.Metadata);
        Assert.Equal(trustState == "trusted", state.ActivationId.HasValue);
    }
}
