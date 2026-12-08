using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Installation;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class InstallerExchangeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecoversOwnedEntries(bool published)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, Guid.NewGuid().ToString("N"));
        var staging = AtomicDirectorySwap.StagingPath(root, "payload");
        var backup = Path.Combine(root, "payload.bak");
        var runtime = Path.Combine(root, "runtime");
        Directory.CreateDirectory(staging);
        Directory.CreateDirectory(runtime);
        File.WriteAllText(Path.Combine(runtime, "instance"), "runtime");
        string[] entries = ["program", "resources"];
        File.WriteAllText(Path.Combine(root, entries[0]), "old program");
        Directory.CreateDirectory(Path.Combine(root, entries[1]));
        File.WriteAllText(Path.Combine(root, entries[1], "data"), "old data");
        File.WriteAllText(Path.Combine(staging, entries[0]), "new program");
        Directory.CreateDirectory(Path.Combine(staging, entries[1]));
        File.WriteAllText(Path.Combine(staging, entries[1], "data"), "new data");

        Assert.Throws<IOException>(() => AtomicDirectorySwap.SwapOwned(root, "payload", entries,
            () => throw new IOException("interrupted_publication")));
        AtomicDirectorySwap.RecoverOwned(root, "payload", entries, published);
        AtomicDirectorySwap.RecoverOwned(root, "payload", entries, published);

        Assert.Equal(published ? "new program" : "old program", File.ReadAllText(Path.Combine(root, entries[0])));
        Assert.Equal(published ? "new data" : "old data", File.ReadAllText(Path.Combine(root, entries[1], "data")));
        Assert.Equal("runtime", File.ReadAllText(Path.Combine(runtime, "instance")));
        Assert.False(Directory.Exists(staging));
        Assert.False(Directory.Exists(backup));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CompletesTarget(bool initialized)
    {
        using var fixture = new InstallerOwnedFixture(initialized);
        var payload = Payload(fixture);
        InstallerRegistrationFixture.Checkpoint(fixture.Runtime);
        var before = RuntimeEntries();
        var oldObjects = PhysicalTreeIdentity.Capture(fixture.Product.Application,
            ApplicationTree.Capture(fixture.Scanner, fixture.Product.Application, default));
        using var gate = InstallerRuntimeGate.Acquire(fixture.Product.Application);
        var frame = Prepare(fixture);
        fixture.Product.Owner.ApplyTransition(frame.Original.ApplicationRoot, frame.TransactionId, payload, Work(fixture));
        var identity = new InstallationAnchor(fixture.Product.Paths.ManagerRoot, fixture.Product.Paths.RegistryKey).Read(frame.Original.ApplicationRoot);
        Assert.Equal(fixture.Identity, identity);
        Assert.False(File.Exists(fixture.Product.Pending));
        Assert.False(File.Exists(InstallerExchange.Marker(frame.Original.ApplicationRoot)));
        InstallerRegistrationFixture.Checkpoint(fixture.Runtime);
        Assert.Equal(before, RuntimeEntries());
        Assert.NotEqual(oldObjects.Single(item => item.RelativePath == ApplicationTree.HostEntry).Identity,
            PhysicalObjectIdentity.Read(Path.Combine(frame.Original.ApplicationRoot, ApplicationTree.HostEntry)));

        FileTreeEntry[] RuntimeEntries() => fixture.Scanner.Capture(fixture.Runtime.RuntimeRoot, default).Entries
            .Where(entry => !InstallerRegistrationFixture.IsSqliteSidecar(entry.RelativePath)).ToArray();
    }

    private static InstallerExchangePlan Prepare(InstallerOwnedFixture fixture)
    {
        var product = fixture.Product;
        var action = product.Owner.BeginTransition(product.Application, product.Transaction, product.Target,
            InstallerRetainedFixture.Parent(), Work(fixture));
        product.Owner.PreserveTransition(product.Application, product.Transaction);
        return action;
    }

    internal static string Payload(InstallerOwnedFixture fixture)
    {
        var path = Path.Combine(fixture.Product.Root, "staged-payload");
        var snapshot = ApplicationTree.Capture(fixture.Scanner, fixture.Product.Application, default);
        foreach (var entry in snapshot.Entries.Where(entry => entry.Kind == FileObjectKind.File))
        {
            var target = Path.Combine(path, entry.RelativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(fixture.Product.Application, entry.RelativePath), target);
        }
        return path;
    }

    private static string Work(InstallerOwnedFixture fixture) => Path.Combine(fixture.Product.Root, "transition-inspection");

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string filename, string existingFilename, IntPtr reserved);
}
