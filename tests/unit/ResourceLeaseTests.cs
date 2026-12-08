using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using Xunit;

namespace NexusPipeline.CoreTests;

public sealed class ResourceLeaseTests
{
    [Fact(DisplayName = "Conflicting Concurrent Multi Resource Requests Never Retain A Partial Claim Or Lifecycle Write")]
    public async Task KeepsAtomicAdmission()
    {
        var (_, lifecycle, manager) = Ready();
        using var held = Accepted(manager, Guid.NewGuid(), new("blob:a", ResourceClaimMode.Mutation));
        var results = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() => manager.TryAcquire(Guid.NewGuid(),
            [new("blob:a", ResourceClaimMode.Mutation), new("blob:b", ResourceClaimMode.Mutation)]))));
        Assert.All(results, result => { Assert.Null(result.Lease); Assert.Equal(ResourceLeaseDenial.Conflict, result.Denial); });
        using (Accepted(manager, Guid.NewGuid(), new("blob:b", ResourceClaimMode.Mutation))) { }
        held.Dispose();
        Assert.NotNull(lifecycle.RequestClose(Guid.NewGuid(), Guid.NewGuid()).Permit);
    }

    private static ResourceOperationLease Accepted(ResourceLeaseManager manager, Guid operation, ResourceClaim claim)
    {
        var result = manager.TryAcquire(operation, [claim]);
        Assert.Equal(ResourceLeaseDenial.None, result.Denial);
        return Assert.IsType<ResourceOperationLease>(result.Lease);
    }

    private static (RecoveryIndex, HostLifecycle, ResourceLeaseManager) Ready()
    {
        var index = new RecoveryIndex();
        index.PublishVerified(0, 1, []);
        var lifecycle = new HostLifecycle(index, TimeProvider.System);
        return (index, lifecycle, new(lifecycle));
    }
}
