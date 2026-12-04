using System.Collections.Immutable;
using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Journals;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage.Extensions;

[SupportedOSPlatform("windows")]
internal sealed class ExtensionRegistryRecovery(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
    ContractReader contracts, PayloadApplyRoots roots, ResourceLeaseManager resources, RecoveryIndex recovery,
    ExtensionRuntimeLifecycle runtime)
{
    internal async Task RestoreAsync(CancellationToken cancellation, Action<string, string> failed)
    {
        if (database.Recovery.Reason is null) return;
        var entries = ExtensionAssetRecovery.ReadRegistry(instance, database);
        var registered = ExtensionInstalledRows.ReadIds(database, installedOnly: true).ToHashSet(StringComparer.Ordinal);
        using var transport = runtime.ReleaseTrust is { } trust ? new StoreHttpTransport(contracts, trust.Policy,
            () => throw new IOException("extension_registry_package_missing")) : null;
        var workflow = new ExtensionApplyWorkflow(instance, database, lease, contracts, roots, resources, recovery,
            runtime.Catalog, runtime.Activator, transport);
        foreach (var entry in entries.OrderBy(item => item.Package.Catalog?.Identity.Sequence ?? 0))
        {
            if (database.ExtensionRecoveryBlocked(entry.ExtensionId))
            {
                failed(entry.ExtensionId, "extension_asset_recovery_unverified");
                continue;
            }
            if (registered.Contains(entry.ExtensionId)) continue;
            cancellation.ThrowIfCancellationRequested();
            try
            {
                var source = entry.Package;
                if (source.Catalog is { } saved)
                {
                    if (runtime.ReleaseTrust is not { } releaseTrust || runtime.Catalog is not { } catalogStore)
                        throw new IOException("extension_release_trust_unprovisioned");
                    var catalog = new ExtensionCatalogVerifier(contracts, releaseTrust.Policy).Verify(
                        Read(source: saved.Pointer), Read(source: saved.Catalog), Read(source: saved.Signature), saved.Identity.Channel);
                    if (catalog.Identity != saved.Identity || catalog.KeyId != saved.KeyId ||
                        catalog.Entries.SingleOrDefault(item => item.ExtensionId == entry.ExtensionId) != source.Entry)
                        throw new IOException("extension_registry_source_unbound");
                    _ = catalogStore.Accept(Guid.NewGuid(), "host:extension-registry", catalog);
                }
                var target = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(roots.ExtensionPayloadRoot, entry.ExtensionId));
                if (!Directory.Exists(target)) throw new IOException("extension_registry_payload_missing");
                var input = LocalExtensionInput.Read(target, contracts, cancellation);
                if (input.Manifest.ExtensionId != entry.ExtensionId || input.Entry.ManifestSha256 != source.Entry.ManifestSha256)
                    throw new IOException("extension_registry_payload_changed");
                using var archive = ExtensionReceiptFiles.OpenPackage(instance, source.Archive)
                    ?? throw new IOException("extension_registry_package_missing");
                var settings = RestorePreference(entry);
                var request = new ExtensionApplyRequest(PayloadAction.Install, entry.ExtensionId, 0, settings,
                    source.Catalog?.Identity, source.Entry) { LocalApproval = source.LocalApproval, ImportTarget = true };
                await workflow.RunAsync(Guid.NewGuid(), "host:extension-registry", request, _ => { }, cancellation, input).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            {
                failed(entry.ExtensionId, error.Message);
            }
        }

        byte[] Read(BlobReference source) => ExtensionReceiptFiles.ReadProof(instance, source);
    }

    private long RestorePreference(RegisteredExtension entry)
    {
        var store = new HostSettingsStore(database);
        var current = store.Read();
        if (current.Values.Extensions.SingleOrDefault(item => item.ExtensionId == entry.ExtensionId)?.Enabled == entry.Enabled)
            return current.Revision;
        var values = current.Values with
        {
            Extensions = current.Values.Extensions.Where(item => item.ExtensionId != entry.ExtensionId)
                .Append(new ExtensionPreference(entry.ExtensionId, entry.Enabled)).ToImmutableArray()
        };
        var change = new HostSettingsChange(current.Revision, values);
        return store.Commit(HostSettingsStore.Identity(Guid.NewGuid(), "host:extension-registry", change), change, DateTimeOffset.UtcNow).Saved.Revision;
    }
}
