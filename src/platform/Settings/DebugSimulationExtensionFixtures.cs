using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Extensibility;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Settings;

internal sealed partial class DebugSimulationExtensions
{
    private static readonly DateTimeOffset Published = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    internal DebugSimulationExtensions()
    {
        var latest = Seed("current", "Daily Planner", enabled: true);
        Seed("community", "Community Planner", enabled: true, unofficial: true);
        Seed("disabled", "Report Export");
        var update = Seed("update", "Capture Review", enabled: true, version: "0.4.0");
        var secondUpdate = Seed("update-notes", "Session Notes", version: "0.4.0");
        Seed("waiting-removal", "Archive Inspector", reason: "extension_files_removed");
        Seed("damaged", "Archive Index", enabled: true, reason: "extension_files_changed");
        Seed("incompatible", "Legacy Reports", reason: ExtensionManifestAdmission.Incompatible);
        Seed("host-upgrade", "Next Host Preview", reason: "extension_host_version_unsupported");
        Seed("unavailable", "Session Monitor", enabled: true, reason: "extension_startup_activation_failed");
        SeedLocal("local-approval", "Local Notebook", "pendingApproval");
        SeedLocal("local-verification", "Local Release", "awaitingVerification");
        SeedLocal("local-unverified", "Unverified Intake", "unavailable", "extension_local_source_unverified");

        ImmutableArray<ExtensionCatalogEntry> entries =
        [
            latest, Release(update.ExtensionId, update.ArtifactName), Release(secondUpdate.ExtensionId, secondUpdate.ArtifactName),
            Release("debug-store-install", "Schedule Assistant"),
            Release("debug-store-new-host", "Host Integration Preview", minimum: "99.0.0")
        ];
        foreach (var channel in Enum.GetValues<ExtensionStoreChannel>()) _catalogs.Add(channel, CreateCatalog(channel, 1, entries));
        Record(Guid.NewGuid(), null, latest, "extension.apply", _installed[latest.ExtensionId].State,
            ExtensionApplyOutcome.Installed, ExtensionApplyAction.Install);
    }

    private ExtensionCatalogEntry Seed(string suffix, string name, bool enabled = false,
        bool unofficial = false, string? reason = null, string version = "0.5.0")
    {
        var entry = Release("debug-plugin-" + suffix, name, version,
            reason == "extension_host_version_unsupported" ? "99.0.0" : UpdateReleaseTrust.CurrentVersion);
        _installed.Add(entry.ExtensionId, new(Installed(entry, 1, enabled, unofficial, reason), entry));
        return entry;
    }

    private void SeedLocal(string suffix, string name, string state, string? reason = null)
    {
        var id = "debug-plugin-" + suffix;
        var digest = Digest($"{_generation:D}/{id}");
        _local.Add(digest, new(digest, id, name, "Offline local package for debug simulation.", "managed-code",
            "0.5.0", UpdateReleaseTrust.CurrentVersion, id + ".zip", [], state, reason) { DiscoveryId = digest, CanReject = true });
    }

    private ExtensionCatalogView CreateCatalog(ExtensionStoreChannel channel, long sequence,
        ImmutableArray<ExtensionCatalogEntry> entries)
    {
        var origin = sequence == 1 ? Published : DateTimeOffset.UtcNow;
        var digest = Digest($"{_generation:D}/{channel}/{sequence}/" +
            string.Join("/", entries.Select(item => item.ArtifactSha256)));
        return new(new(channel, _generation, sequence, digest), origin, entries);
    }

    private static ExtensionCatalogEntry Release(string id, string name, string version = "0.5.0", string? minimum = null)
    {
        var summary = $"Offline debug package for {name}.";
        var metadata = new ExtensionMetadata("en-US", name, "", summary, "NexusPipeline",
            [], ImmutableDictionary<string, ExtensionLocaleText>.Empty, Published, Published);
        var artifact = Encoding.UTF8.GetBytes($"{id}/{version}");
        var result = new ExtensionCatalogEntry(id, name, version, "managed-code", minimum ?? UpdateReleaseTrust.CurrentVersion,
            SdkIdentity.Version, $"https://packages.invalid/{id}-{version}.zip", artifact.Length,
            Convert.ToHexStringLower(SHA256.HashData(artifact)), "") { Metadata = metadata };
        return result with { ManifestSha256 = Digest(Manifest(result).GetRawText()) };
    }

    private static ExtensionRuntimeState Installed(ExtensionCatalogEntry entry, long revision, bool enabled,
        bool unofficial = false, string? reason = null) =>
        new(entry.ExtensionId, revision, true, enabled, enabled && reason is null ? Guid.NewGuid() : null, reason)
        {
            IsUnofficial = unofficial, PackageVersion = entry.PackageVersion, Kind = entry.Kind,
            ArtifactName = entry.ArtifactName, Metadata = entry.Metadata
        };

    private static JsonElement Manifest(ExtensionCatalogEntry entry) => JsonSerializer.SerializeToElement(new
    {
        format = "nexus.extension.manifest", version = 1, entry.ExtensionId, entry.ArtifactName,
        displayName = entry.Metadata!.DisplayName, entry.PackageVersion, entry.Kind, entry.SdkVersion,
        entry.MinHostVersion, capabilities = Array.Empty<string>(), entry.Metadata
    }, RuntimeDocumentFile.Json);

    private static IReadOnlyDictionary<string, string> Documents(ExtensionCatalogEntry entry) =>
        Documents(entry.ArtifactName, entry.PackageVersion);

    internal static IReadOnlyDictionary<string, string> Documents(string name, string version) =>
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["README.md"] = $"# {name}\n\nThis offline sample is available in the debug plugin center.\n\n" +
                "## Try it\n\nUse the plugin center to review its version and available actions. " +
                "Changes made in this catalog belong to the current simulation.\n",
            ["CHANGELOG.md"] = $"# Changelog\n\n## {version}\n\n- Provides an offline release preview.\n" +
                "- Includes package details for the debug plugin center.\n"
        };

    private static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static string[] ReadAvailable(NexusStateDatabase database)
    {
        var contracts = new ContractReader();
        var admission = new ExtensionManifestAdmission(contracts);
        var specialized = new List<string>();
#if NEXUS_FAST_BUILD
        var development = FastExtensionPayloads.ForApplication(PhysicalPathPolicy.RuntimeApplicationDirectory(), contracts);
        foreach (var (id, payload) in development)
            if (IsSpecialized(payload.Manifest.Kind, payload.Manifest.Capabilities)) specialized.Add(id);
#endif
        foreach (var id in ExtensionInstalledRows.ReadIds(database, installedOnly: true))
        {
#if NEXUS_FAST_BUILD
            if (development.ContainsKey(id)) continue;
#endif
            var saved = ExtensionInstalledRows.Read(database, id);
            if (saved is not null && admission.ReadInstalled(saved) is { } manifest &&
                IsSpecialized(manifest.Kind, manifest.Capabilities)) specialized.Add(id);
        }
        return specialized.OrderBy(DebugGameProfiles.Priority).ThenBy(id => id, StringComparer.Ordinal).ToArray();
    }

    private static bool IsSpecialized(string kind, IReadOnlyList<string> capabilities) =>
        kind == "data-specialized" || (capabilities.Contains("task.adapt") && capabilities.Contains("execution.drive"));
}
