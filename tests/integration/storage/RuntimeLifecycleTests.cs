using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class RuntimeLifecycleTests
{

    [Fact(DisplayName = "A New Runtime Without Production Trust Starts Empty And Stops Its One Formal Inventory")]
    public async Task StartsEmptyInventory()
    {
        using var fixture = new ExtensionCatalogFixture();
        var roots = new PayloadApplyRoots(Path.Combine(fixture.Instance.RuntimeRoot, "host"),
            Path.Combine(fixture.Instance.RuntimeRoot, "extensions"));
        await using var runtime = new ExtensionRuntimeLifecycle(fixture.Instance, fixture.Database, fixture.Lease,
            fixture.Contracts, roots, fixture.Resources, fixture.Index, new ExecutionProviderRegistry(), null);
        Assert.False(runtime.HasReleaseTrust); await runtime.StartAsync(default); Assert.Empty(runtime.ReadStates());
        await runtime.StopAsync(TimeSpan.FromSeconds(5)); await runtime.StopAsync(TimeSpan.FromSeconds(5));
        await Assert.ThrowsAsync<IOException>(() => runtime.StartAsync(default));
    }
}
