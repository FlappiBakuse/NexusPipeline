using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

internal sealed record InstalledActivationResult(string ExtensionId, long InstalledRevision, Guid ActivationId);

[SupportedOSPlatform("windows")]
internal sealed class InstalledActivationService(RuntimeInstance instance, NexusStateDatabase database,
    InstanceLease lease, ContractReader contracts, PayloadApplyRoots roots, ResourceLeaseManager resources,
    RecoveryIndex recovery, ExtensionCatalogStore? catalog, ExtensionActivator activator)
{
    internal async ValueTask<InstalledActivationResult> ActivateAsync(string extensionId,
        CancellationToken acceptedHostCancellation, NexusPipeline.Platform.Processes.ProcessIdentityLease? executor)
    {
        using var profile = StartupProfile.Begin("extension.activation", extensionId);
        lease.VerifyHeld(instance);
        lease.RequireExtensionActivator(activator, resources);
        acceptedHostCancellation.ThrowIfCancellationRequested();
        if (!resources.UsesRecoveryIndex(recovery)) throw new IOException("extension_installed_activation_unbound");
        ExtensionProjectionPublication.PublishIfDirty(instance, database, lease, contracts, roots, resources, recovery);
        IReadOnlyList<ResourceClaim> claims;
        using (DirectoryAttributeScope.Hold(instance))
        using (InstanceReadScope.Hold(instance, contracts))
        using (DatabaseReadScope.Hold(database.DatabasePath))
        {
            var installed = new ExtensionInstalledEvidence(instance, database, contracts, roots).ReadCurrent(extensionId)
                ?? throw new IOException("extension_installed_activation_unbound");
            claims = InstalledActivationOrigin.Claims(instance, installed);
        }
        using var root = resources.TryAcquire(Guid.NewGuid(), claims).Lease
            ?? throw new IOException("extension_installed_activation_resources_unavailable");
        using var inventory = await activator.ReserveForApplyAsync(root, extensionId, acceptedHostCancellation, false).ConfigureAwait(false);
        return await ActivateReservedAsync(root, inventory, extensionId, acceptedHostCancellation, executor).ConfigureAwait(false);
    }

    internal async ValueTask<InstalledActivationResult> ActivateReservedAsync(ResourceOperationLease root,
        ExtensionActivator.ApplyReservation inventory, string extensionId, CancellationToken acceptedHostCancellation,
        NexusPipeline.Platform.Processes.ProcessIdentityLease? executor)
    {
        lease.VerifyHeld(instance); lease.RequireExtensionActivator(activator, resources);
        acceptedHostCancellation.ThrowIfCancellationRequested();
        if (database.ExtensionRecoveryBlocked(extensionId)) throw new IOException("extension_asset_recovery_unverified");
        using var origin = InstalledActivationOrigin.Prepare(instance, database, lease, contracts, roots, catalog,
            resources, recovery, root, inventory, extensionId, executor);
        await using var source = PreparedExtensionActivation.PrepareInstalled(origin, instance, database, lease,
            contracts, roots, root, inventory, acceptedHostCancellation);
        await using var activation = await inventory.PrepareCandidateAsync(source).ConfigureAwait(false);
        activation.PublishInstalled();
        _ = activation.CompleteCommitted();
        return new(extensionId, origin.InstalledRevision, activation.ActivationId);
    }

}
