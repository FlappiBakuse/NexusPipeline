using System.Runtime.Versioning;
using System.Text;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Installation;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class InstallerTransitionTests
{
    [Theory(DisplayName = "Active Setup Preparation Requires Its Startup Guard Exclusive Runtime And Unchanged Source Before Any Checkpoint")]
    [InlineData("guard")]
    [InlineData("runtime")]
    [InlineData("application")]
    [InlineData("work")]
    public void RequiresSourceAdmission(string fault)
    {
        using var fixture = new InstallerOwnedTests.OwnedFixture(initialized: true);
        using var running = fault == "runtime" ? InstanceLease.Acquire(fixture.Runtime, new()) : null;
        using var gate = fault == "guard" ? null : InstallerRuntimeGate.Acquire(fixture.Product.Application);
        if (fault == "application") File.AppendAllText(Path.Combine(fixture.Product.Application, "README.md"), "Unknown application bytes");
        var work = fault == "work" ? Path.Combine(fixture.Runtime.RuntimeRoot, "inspection") : Work(fixture);
        Assert.Throws<IOException>(() => fixture.Product.Owner.BeginTransition(fixture.Product.Application, fixture.Product.Transaction,
            fixture.Product.Target, InstallerRetainedFixture.Parent(), work));
        Assert.False(File.Exists(InstallerExchange.Marker(fixture.Product.Application)));
    }

    [Theory(DisplayName = "Active Setup Replay Rejects Changed Transaction Target Or Source And Preserves Original Prepared Evidence")]
    [InlineData("transaction")]
    [InlineData("target")]
    [InlineData("source")]
    public void PreservesChangedReplay(string fault)
    {
        using var fixture = new InstallerOwnedTests.OwnedFixture(initialized: false);
        using var gate = InstallerRuntimeGate.Acquire(fixture.Product.Application);
        _ = Begin(fixture);
        var path = InstallerExchange.Marker(fixture.Product.Application); var original = File.ReadAllBytes(path);
        var target = fixture.Product.Target;
        if (fault == "target")
        {
            var bytes = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(target.Bytes.Span) + " ");
            target = InstallerTargetManifest.Read(bytes, InstallerIdentityFixture.Digest(bytes), "test");
        }
        if (fault == "source") File.AppendAllText(Path.Combine(fixture.Product.Application, "README.md"), "Preserve changed source");
        Assert.Throws<IOException>(() => fixture.Product.Owner.BeginTransition(fixture.Product.Application,
            fault == "transaction" ? Guid.NewGuid() : fixture.Product.Transaction, target, InstallerRetainedFixture.Parent(), Work(fixture)));
        Assert.Equal(original, File.ReadAllBytes(path));
    }

    private static InstallerExchangePlan Begin(InstallerOwnedTests.OwnedFixture fixture) =>
        fixture.Product.Owner.BeginTransition(fixture.Product.Application, fixture.Product.Transaction,
            fixture.Product.Target, InstallerRetainedFixture.Parent(), Work(fixture));

    private static string Work(InstallerOwnedTests.OwnedFixture fixture) =>
        Path.Combine(fixture.Product.Root, "inspection");
}
