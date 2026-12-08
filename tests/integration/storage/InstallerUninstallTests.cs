using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Installation;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class InstallerUninstallTests
{
    [Theory(DisplayName = "Default Uninstall Preserves User Data And Removes Volatile Runtime Directories")]
    [InlineData(false)]
    [InlineData(true)]
    public void KeepsRuntimeData(bool initialized)
    {
        using var fixture = new InstallerUninstallFixture();
        if (initialized) { fixture.Initialize(); File.WriteAllText(Path.Combine(fixture.Instance.RuntimeRoot, "user-preservation.txt"), "Retained user bytes"); }
        var layout = new RuntimeLayout(fixture.Instance);
        File.WriteAllText(Path.Combine(layout.Temp, "pending.txt"), "Temporary");
        File.WriteAllText(Path.Combine(layout.DesktopProfile, "cache.txt"), "Cache");
        var identityBytes = File.ReadAllBytes(Path.Combine(fixture.Instance.RuntimeRoot, "instance.json"));
        var savedData = Snapshot(layout.Data);
        var savedSecrets = Snapshot(Path.Combine(fixture.Instance.RuntimeRoot, "secrets"));
        var savedState = File.Exists(layout.Database) ? PhysicalObjectIdentity.Read(layout.Database) : null;
        var log = Path.Combine(fixture.Product.Application, "uninstall/unins000.dat");
        var nativeBytes = File.ReadAllBytes(log);
        using var nativeLog = new FileStream(log, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        using var gate = InstallerRuntimeGate.Acquire(fixture.Product.Application);
        var retained = fixture.Owner.KeepData(fixture.Product.Application, Guid.NewGuid(), fixture.Native, fixture.WorkRoot);
        Assert.Equal(fixture.Identity with { State = "retained-data" }, retained);
        Assert.Equal(retained, new InstallationAnchor(fixture.Product.Paths.ManagerRoot, fixture.Product.Paths.RegistryKey).Read(fixture.Product.Application));
        AssertRetained();
        nativeLog.Position = 0;
        var retainedBytes = new byte[nativeBytes.Length]; nativeLog.ReadExactly(retainedBytes);
        Assert.Equal(nativeBytes, retainedBytes);
        Assert.False(File.Exists(fixture.Product.Pending));
        Assert.Equal(retained, fixture.Owner.KeepData(fixture.Product.Application, Guid.NewGuid(), fixture.Native, fixture.WorkRoot));
        AssertRetained();

        void AssertRetained()
        {
            Assert.Equal(identityBytes, File.ReadAllBytes(Path.Combine(fixture.Instance.RuntimeRoot, "instance.json")));
            Assert.Equal(savedData, Snapshot(layout.Data));
            Assert.Equal(savedSecrets, Snapshot(Path.Combine(fixture.Instance.RuntimeRoot, "secrets")));
            Assert.Equal(savedState, File.Exists(layout.Database) ? PhysicalObjectIdentity.Read(layout.Database) : null);
            Assert.False(Directory.Exists(layout.Temp));
            Assert.False(Directory.Exists(layout.DesktopProfile));
        }

    }

    private static string Snapshot(string root)
    {
        var tree = new FileTreeScanner(SnapshotBudget.Default).Capture(root, default);
        return System.Text.Json.JsonSerializer.Serialize(new { tree, objects = PhysicalTreeIdentity.Capture(root, tree) });
    }
}
