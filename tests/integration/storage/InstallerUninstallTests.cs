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
    [Fact(DisplayName = "Installer Admission Reads An Actual Published Runtime Through The Complete Read Only Recovery Boundary")]
    public void AdmitsPublishedRuntime()
    {
        var assembly = Environment.GetEnvironmentVariable("NEXUS_PRODUCT_ASSEMBLY") ?? throw new IOException("product_assembly_required");
        var runtime = PhysicalPathPolicy.NormalizeWithoutLinks(Environment.GetEnvironmentVariable("NEXUS_INSTALLER_RUNTIME") ??
            Path.Combine(Path.GetDirectoryName(assembly)!, "runtime"));
        var application = Path.GetDirectoryName(runtime)!;
        using var release = JsonDocument.Parse(File.ReadAllBytes(assembly));
        var host = Assert.Single(release.RootElement.GetProperty("files").EnumerateArray(),
            file => file.GetProperty("path").GetString() == "NexusPipeline.exe");
        using (var binary = File.OpenRead(Path.Combine(application, "NexusPipeline.exe")))
        {
            Assert.Equal(host.GetProperty("sizeBytes").GetInt64(), binary.Length);
            Assert.Equal(host.GetProperty("sha256").GetString(), Convert.ToHexStringLower(SHA256.HashData(binary)));
        }
        var instance = new InstanceRoot(new()).OpenExisting(runtime);
        var original = Snapshot(runtime);
        var isolated = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "installer-admission-" + Guid.NewGuid().ToString("N"));
        var work = Path.Combine(Directory.CreateDirectory(isolated).FullName, "diagnostics");
        Assert.False(Directory.Exists(work));
        var state = Path.Combine(runtime, "state");
        using (var lease = InstanceLease.Acquire(instance, new()))
        {
            string[] main = ["nexus.db"];
            var before = Directory.EnumerateFiles(state).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(main, before.Select(Path.GetFileName).Where(name => name!.EndsWith(".db", StringComparison.Ordinal)));
            var evidence = RuntimeFingerprint.CaptureFileEvidence(before);
            var ready = new InstallerRuntimeAdmission(instance).Open(lease, work, null);
            Assert.NotNull(ready);
            Assert.True(ready.Recovery.Current.IsReady);
            var after = Directory.EnumerateFiles(state).Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(before, after);
            Assert.Equal(evidence, RuntimeFingerprint.CaptureFileEvidence(after));
        }
        Assert.Equal(original, Snapshot(runtime));
        Assert.Equal(work, Assert.Single(Directory.EnumerateFileSystemEntries(isolated)));
        Assert.Empty(Directory.EnumerateFileSystemEntries(work));
    }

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

    [Theory(DisplayName = "Uninstall Requires The Sealed Actual Native Parent Private Worker And Held Installer Guard Before Effects")]
    [InlineData("worker")]
    [InlineData("native")]
    [InlineData("guard")]
    public void RequiresNativeHandoff(string fault)
    {
        using var fixture = new InstallerUninstallFixture();
        var identity = fixture.Identity;
        if (fault == "worker") fixture.Save(identity with { Worker = identity.Worker with { Sha256 = new('a', 64) } });
        if (fault == "native") fixture.Save(identity with { NativeEngine = identity.NativeEngine with { Sha256 = new('b', 64) } });
        var before = File.ReadAllBytes(Path.Combine(fixture.Product.Paths.ManagerRoot, InstallationAnchor.IdentityFile));
        using var guard = fault == "guard" ? null : InstallerRuntimeGate.Acquire(fixture.Product.Application);
        Assert.Throws<IOException>(() => fixture.Owner.KeepData(fixture.Product.Application, Guid.NewGuid(), fixture.Native, fixture.WorkRoot));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(fixture.Product.Paths.ManagerRoot, InstallationAnchor.IdentityFile)));
        Assert.False(File.Exists(fixture.Product.Pending));
    }

    [Fact(DisplayName = "Default Uninstall Rejects A Live Runtime Lease Before Metadata Or Runtime Changes")]
    public void RequiresStoppedRuntime()
    {
        using var fixture = new InstallerUninstallFixture();
        using var live = InstanceLease.Acquire(fixture.Instance, new());
        using var guard = InstallerRuntimeGate.Acquire(fixture.Product.Application);
        var before = File.ReadAllBytes(Path.Combine(fixture.Product.Paths.ManagerRoot, InstallationAnchor.IdentityFile));
        Assert.Throws<IOException>(() => fixture.Owner.KeepData(fixture.Product.Application, Guid.NewGuid(), fixture.Native, fixture.WorkRoot));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(fixture.Product.Paths.ManagerRoot, InstallationAnchor.IdentityFile)));
        Assert.False(File.Exists(fixture.Product.Pending));
    }

    [Theory(DisplayName = "Uninstall Admission Preserves Unknown Runtime Database Payload And Manager Inputs")]
    [InlineData("runtime")]
    [InlineData("database")]
    [InlineData("payload")]
    [InlineData("manager")]
    [InlineData("uninstall")]
    public void PreservesUnknownInputs(string fault)
    {
        using var fixture = new InstallerUninstallFixture();
        var file = Path.Combine(fixture.Instance.RuntimeRoot, "foreign.json");
        if (fault == "database") { fixture.Initialize(); file = Path.Combine(fixture.Instance.RuntimeRoot, "state/nexus.db"); }
        if (fault == "payload") file = Path.Combine(fixture.Product.Application, "README.md");
        if (fault == "manager") file = Path.Combine(fixture.Product.Paths.ManagerRoot, "foreign.txt");
        if (fault == "uninstall") file = Path.Combine(fixture.Product.Application, "uninstall/foreign.txt");
        File.WriteAllText(file, "Retained unknown source bytes");
        var bytes = File.ReadAllBytes(file); var physical = PhysicalObjectIdentity.Read(file);
        var identity = File.ReadAllBytes(Path.Combine(fixture.Product.Paths.ManagerRoot, InstallationAnchor.IdentityFile));
        using var guard = InstallerRuntimeGate.Acquire(fixture.Product.Application);
        Assert.Throws<IOException>(() => fixture.Owner.KeepData(fixture.Product.Application, Guid.NewGuid(), fixture.Native, fixture.WorkRoot));
        Assert.Equal(bytes, File.ReadAllBytes(file)); Assert.Equal(physical, PhysicalObjectIdentity.Read(file));
        Assert.Equal(identity, File.ReadAllBytes(Path.Combine(fixture.Product.Paths.ManagerRoot, InstallationAnchor.IdentityFile)));
    }

    [Fact(DisplayName = "Uninstall Removes Owned Startup Through The Existing Durable Settings Intent Before Retaining User Data")]
    public void OrdersStartupRemoval()
    {
        using var fixture = new InstallerUninstallFixture(); var database = fixture.Initialize(autoStart: true);
        var saved = new HostSettingsStore(database).Read();
        fixture.Startup.BeforeMutation = () => Assert.False(new HostSettingsStore(database).Read().Values.AutoStart);
        using var guard = InstallerRuntimeGate.Acquire(fixture.Product.Application);
        fixture.Owner.KeepData(fixture.Product.Application, Guid.NewGuid(), fixture.Native, fixture.WorkRoot);
        using var config = new RuntimeConfigStore(fixture.Instance, watch: false, beforeCapture: null);
        Assert.Equal(saved.Values with { AutoStart = false }, config.Read(true).Settings);
        Assert.False(Directory.Exists(new RuntimeLayout(fixture.Instance).State));
        Assert.Equal(1, fixture.Startup.Deletes); Assert.False(File.Exists(fixture.Startup.Path));
        Assert.False(File.Exists(fixture.Product.Pending));
    }

    [Fact(DisplayName = "Unknown Startup Removal Stops Uninstall And Keeps The Original Installation Identity And Native Evidence")]
    public void PreservesStartupUnknown()
    {
        using var fixture = new InstallerUninstallFixture(); fixture.Initialize(autoStart: true);
        fixture.Startup.BeforeMutation = () => throw new IOException("controlled_outcome_unknown");
        var identity = File.ReadAllBytes(Path.Combine(fixture.Product.Paths.ManagerRoot, InstallationAnchor.IdentityFile));
        using var guard = InstallerRuntimeGate.Acquire(fixture.Product.Application);
        Assert.Throws<IOException>(() => fixture.Owner.KeepData(fixture.Product.Application, Guid.NewGuid(), fixture.Native, fixture.WorkRoot));
        Assert.Equal(identity, File.ReadAllBytes(Path.Combine(fixture.Product.Paths.ManagerRoot, InstallationAnchor.IdentityFile)));
        Assert.True(File.Exists(fixture.Startup.Path)); Assert.False(File.Exists(fixture.Product.Pending));
    }

    private static string Snapshot(string root)
    {
        var tree = new FileTreeScanner(SnapshotBudget.Default).Capture(root, default);
        return System.Text.Json.JsonSerializer.Serialize(new { tree, objects = PhysicalTreeIdentity.Capture(root, tree) });
    }
}
