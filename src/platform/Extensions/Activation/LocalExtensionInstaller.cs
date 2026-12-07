using System.Runtime.Versioning;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
internal sealed class LocalExtensionInstaller(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
    ContractReader contracts, PayloadApplyRoots roots, ResourceLeaseManager resources, ExtensionRuntimeLifecycle runtime)
{
    internal async Task InstallAllAsync(string directory, ExtensionStoreChannel channel, CancellationToken cancellation, bool onlyUninstalled)
    {
        directory = PhysicalPathPolicy.NormalizeWithoutLinks(directory);
        if (!Directory.Exists(directory)) throw new IOException("extension_bundle_missing");
        var catalog = Verify(directory, channel, runtime, contracts);
        await InstallAsync(directory, catalog, catalog.Entries, "local:bundled-installation", onlyUninstalled,
            deferActivation: false, cancellation).ConfigureAwait(false);
    }

    internal async Task InstallAsync(string directory, VerifiedExtensionCatalog catalog, IEnumerable<ExtensionCatalogEntry> entries,
        string subject, bool onlyUninstalled, bool deferActivation, CancellationToken cancellation)
    {
        var store = runtime.Catalog ?? throw new IOException("extension_release_trust_unprovisioned");
        var selected = entries.Select(entry => (Entry: entry, Original: ExtensionInstalledRows.Read(database, entry.ExtensionId)))
            .Where(item => item.Original?.Metadata.IsInstalled != true ||
                !onlyUninstalled && item.Original.Metadata.Package.ArchiveSha256 != item.Entry.ArtifactSha256)
            .ToArray();
        if (selected.Length == 0 && store.ReadCached(catalog.Identity.Channel) is { } current &&
            current.Identity == catalog.Identity && current.PointerBytes().AsSpan().SequenceEqual(catalog.PointerBytes()) &&
            current.SignatureBytes().AsSpan().SequenceEqual(catalog.SignatureBytes())) return;
        foreach (var item in selected)
            if (!File.Exists(PathGuard.Resolve(directory, ArchiveName(item.Entry)))) throw new IOException("extension_bundle_package_missing");
        store.Accept(Guid.NewGuid(), subject, catalog);
        var install = new ExtensionInstallService(instance, database, lease, contracts, roots, resources, runtime);
        foreach (var (entry, original) in selected)
        {
            cancellation.ThrowIfCancellationRequested();
            var action = original?.Metadata.IsInstalled == true ? PayloadAction.Upgrade : PayloadAction.Install;
            var request = new ExtensionApplyRequest(action, entry.ExtensionId, original?.Metadata.Revision ?? 0,
                new HostSettingsStore(database).Read().Revision, catalog.Identity, entry);
            await install.RunAsync(Guid.NewGuid(), subject, request, cancellation,
                bundleArchive: PathGuard.Resolve(directory, ArchiveName(entry)), deferActivation: deferActivation).ConfigureAwait(false);
        }
    }

    internal static VerifiedExtensionCatalog Verify(string directory, ExtensionStoreChannel channel,
        ExtensionRuntimeLifecycle runtime, ContractReader contracts)
    {
        var trust = runtime.ReleaseTrust ?? throw new IOException("extension_release_trust_unprovisioned");
        return new ExtensionCatalogVerifier(contracts, trust.Policy).Verify(Read(directory, "index.json"),
            Read(directory, "catalog.json"), Read(directory, "catalog.sig.json"), channel);
    }

    internal static string ArchiveName(ExtensionCatalogEntry entry) => entry.ArtifactName + "-" + entry.PackageVersion + ".zip";

    internal static byte[] Read(string directory, string name, int maximum = StrictJson.MaximumBytes)
    {
        using var stream = RuntimeFilePayloads.OpenSource(PathGuard.Resolve(directory, name));
        if (stream.Length < 1 || stream.Length > maximum) throw new IOException("extension_bundle_metadata_size_invalid");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }
}
