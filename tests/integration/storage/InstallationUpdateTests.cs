using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Installation;
using NexusPipeline.Platform.Maintenance;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class InstallationUpdateTests
{
    [Fact(DisplayName = "Installed Update Source Freezes Original Native Metadata Identity And Runtime Before Any Publication")]
    public void FreezesInstallationSource()
    {
        using var fixture = new InstallationUpdateFixture();
        Assert.NotNull(fixture.Source.Installation);
        Assert.Contains(fixture.Source.Installation, UpdateSourceCodec.References(fixture.Source));
        var original = new MaintenanceInstallation(fixture.Instance, new()).ReadOriginal(fixture.Source.Installation!, fixture.Plan.TargetPath, fixture.Plan.Before, "test");
        Assert.Equal(fixture.Original, original);
        Assert.Equal("0.18.0", Version(fixture));
        Assert.False(Directory.Exists(Path.Combine(fixture.Product.Paths.ManagerRoot, "unexpected-metadata")));
        _ = new UpdateSourceCodec(fixture.Instance, new()).RequireFrozenBinding(fixture.Source, fixture.Plan);
        new MaintenanceInstallation(fixture.Instance, new()).RequireOriginal(fixture.Source, fixture.Plan, "test");
    }

    [Fact(DisplayName = "Installed Metadata Publication Preserves Native Worker Engine Runtime And Installation Identity While Updating The Bound Manifest")]
    public void PublishesVerifiedMetadata()
    {
        using var fixture = new InstallationUpdateFixture(); fixture.Switch();
        var prepared = fixture.Prepare();
        var runtime = File.ReadAllBytes(Path.Combine(fixture.Instance.RuntimeRoot, "instance.json"));
        new MaintenanceInstallation(fixture.Instance, new()).Publish(fixture.Source, fixture.Plan, "test", prepared);
        var current = new InstallationAnchor(fixture.Product.Paths.ManagerRoot, fixture.Product.Paths.RegistryKey).Read(fixture.Plan.TargetPath)!;
        Assert.Equal(fixture.Original with { ManifestSha256 = fixture.Source.PayloadManifest.Sha256, ProductVersion = "0.18.1" }, current);
        Assert.Equal("0.18.1", Version(fixture));
        Assert.Equal(runtime, File.ReadAllBytes(Path.Combine(fixture.Instance.RuntimeRoot, "instance.json")));
        Assert.False(Directory.Exists(Path.Combine(fixture.Product.Paths.ManagerRoot, "unexpected-metadata")));
        new MaintenanceInstallation(fixture.Instance, new()).Publish(fixture.Source, fixture.Plan, "test", prepared);
    }

    [Fact(DisplayName = "Uncommitted Installation Preparation Cancels Without Changing Original Metadata Or Data")]
    public void PreparationLeavesMetadataUntouched()
    {
        using var fixture = new InstallationUpdateFixture();
        var seal = Path.Combine(fixture.Product.Paths.ManagerRoot, InstallationAnchor.IdentityFile);
        var before = File.ReadAllBytes(seal);
        _ = fixture.Prepare();
        Assert.Equal(before, File.ReadAllBytes(seal));
        Assert.Equal(fixture.Original, new InstallationAnchor(fixture.Product.Paths.ManagerRoot, fixture.Product.Paths.RegistryKey).Read(fixture.Plan.TargetPath));
        Assert.False(Directory.Exists(Path.Combine(fixture.Product.Paths.ManagerRoot, "unexpected-metadata")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResumesKnownPublication(bool identityWritten)
    {
        using var fixture = new InstallationUpdateFixture();
        fixture.Switch();
        var prepared = fixture.Prepare();
        var paths = fixture.Product.Paths;
        var target = fixture.Original with { ManifestSha256 = fixture.Source.PayloadManifest.Sha256, ProductVersion = "0.18.1" };
        using (var native = Registry.CurrentUser.OpenSubKey(paths.UninstallRegistryKey, writable: true))
            native!.SetValue("DisplayVersion", target.ProductVersion, RegistryValueKind.String);
        if (identityWritten)
            File.WriteAllBytes(Path.Combine(paths.ManagerRoot, InstallationAnchor.IdentityFile), InstallationIdentityCodec.Seal(target));

        new MaintenanceInstallation(fixture.Instance, new()).Publish(fixture.Source, fixture.Plan, "test", prepared);

        Assert.Equal("0.18.1", Version(fixture));
        Assert.Equal(target, new InstallationAnchor(paths.ManagerRoot, paths.RegistryKey).Read(fixture.Plan.TargetPath));
    }

    [Theory(DisplayName = "Unknown Installation Metadata Preserves The Original Native Version Before Any New Publication")]
    [InlineData("pending")]
    [InlineData("worker")]
    [InlineData("registry")]
    [InlineData("manager")]
    [InlineData("source")]
    public void PreservesUnknownMetadata(string fault)
    {
        using var fixture = new InstallationUpdateFixture(); fixture.Switch();
        var prepared = fixture.Prepare();
        var identity = File.ReadAllBytes(Path.Combine(fixture.Product.Paths.ManagerRoot, InstallationAnchor.IdentityFile));
        var pending = Path.Combine(fixture.Product.Paths.ManagerRoot, "unexpected-metadata", "identity.pending");
        var worker = Path.Combine(fixture.Product.Paths.ManagerRoot, InstallationAnchor.WorkerFile);
        var managerData = Path.Combine(fixture.Product.Paths.ManagerRoot, "foreign.txt");
        if (fault == "pending")
        {
            Directory.CreateDirectory(Path.Combine(fixture.Product.Paths.ManagerRoot, "unexpected-metadata"));
            File.WriteAllText(pending, "Retained unknown pending identity");
        }
        if (fault == "worker") File.WriteAllText(worker, "Retained unknown worker");
        if (fault == "manager") File.WriteAllText(managerData, "Retained foreign manager data");
        if (fault == "registry")
        {
            using var key = Registry.CurrentUser.OpenSubKey(fixture.Product.Paths.RegistryKey, writable: true);
            key!.SetValue("Unknown", "Retained foreign registry data");
        }
        var source = fixture.Source;
        if (fault == "source") source = source with { Installation = source.PayloadManifest };
        var files = RuntimeFingerprint.CaptureFileEvidence(pending, worker, managerData);
        var ownership = InstallerRegistrationFixture.RegistryEvidence(fixture.Product.Paths.RegistryKey);
        var error = Record.Exception(() => new MaintenanceInstallation(fixture.Instance, new()).Publish(source, fixture.Plan, "test", prepared));
        Assert.True(error is IOException or JsonException);
        Assert.Equal("0.18.0", Version(fixture));
        Assert.Equal(identity, File.ReadAllBytes(Path.Combine(fixture.Product.Paths.ManagerRoot, InstallationAnchor.IdentityFile)));
        Assert.Equal(files, RuntimeFingerprint.CaptureFileEvidence(pending, worker, managerData));
        Assert.Equal(ownership, InstallerRegistrationFixture.RegistryEvidence(fixture.Product.Paths.RegistryKey));
    }

    private static string Version(InstallationUpdateFixture fixture)
    {
        using var key = Registry.CurrentUser.OpenSubKey(fixture.Product.Paths.UninstallRegistryKey, writable: false);
        return (string)key!.GetValue("DisplayVersion")!;
    }
}
