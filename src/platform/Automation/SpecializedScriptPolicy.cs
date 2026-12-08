using NexusPipeline.Core.Automation;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Automation;

internal static class SpecializedScriptPolicy
{
    internal static void RequireAll(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        PayloadApplyRoots? roots, IEnumerable<AutomationScript> scripts)
    {
        Listings? listings = null;
        foreach (var script in scripts.Where(script => script.Kind == AutomationKind.Specialized))
        {
            listings ??= new(instance, database, contracts, roots ?? throw new IOException("automation_extension_roots_required"));
            Require(script, listings.ReadCurrent(script.ExtensionId!));
        }
    }

    internal static Listings? Capture(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        PayloadApplyRoots? roots, string[] extensionIds)
    {
        if (extensionIds.Length == 0) return null;
        var listings = new Listings(instance, database, contracts, roots ?? throw new IOException("automation_extension_roots_required"));
        foreach (var extensionId in extensionIds) _ = listings.ReadCurrent(extensionId);
        return listings;
    }

    internal static void RequireReorderInside(SqliteConnection connection, SqliteTransaction transaction,
        IEnumerable<AutomationScript> scripts, Listings? listings)
    {
        var specialized = scripts.Where(script => script.Kind == AutomationKind.Specialized);
        if (listings is not null) listings.RequireCurrentInside(connection, transaction, specialized);
        else if (specialized.Any()) throw new AutomationConflictException();
    }

    internal sealed class Listings(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        PayloadApplyRoots roots)
    {
        private readonly ExtensionInstallations _installed = new(database, contracts, roots);
        private readonly Dictionary<string, (ExtensionInstalledMetadata Metadata, ExtensionManifest Manifest)> _verified = new(StringComparer.Ordinal);

        internal ExtensionManifest ReadCurrent(string extensionId)
        {
            if (database.InstanceId != instance.InstanceId) throw new IOException("automation_extension_instance_unbound");
            if (_verified.TryGetValue(extensionId, out var listing)) return listing.Manifest;
            var installed = _installed.ReadRuntime(extensionId);
            if (installed?.Metadata.IsInstalled != true) throw new IOException("automation_extension_missing");
            var manifest = ExtensionDetailsReader.ReadListing(installed);
            _verified.Add(extensionId, (installed.Metadata, manifest));
            return manifest;
        }

        internal void RequireCurrentInside(SqliteConnection connection, SqliteTransaction transaction, IEnumerable<AutomationScript> scripts)
        {
            foreach (var listing in _verified.Values)
            {
#if NEXUS_FAST_BUILD
                if (FastExtensionPayloads.ForApplication(roots.HostPayloadRoot, contracts).TryGetValue(listing.Metadata.ExtensionId, out var development))
                {
                    if (development.Evidence.Metadata != listing.Metadata) throw new IOException("extension_installed_evidence_changed");
                    continue;
                }
#endif
                if (ExtensionInstalledRows.ReadCurrentMetadata(connection, transaction, listing.Metadata.ExtensionId) != listing.Metadata)
                    throw new IOException("extension_installed_evidence_changed");
            }
            var matched = new HashSet<string>(StringComparer.Ordinal);
            foreach (var script in scripts)
            {
                if (!_verified.TryGetValue(script.ExtensionId!, out var listing)) throw new AutomationConflictException();
                Require(script, listing.Manifest);
                matched.Add(listing.Metadata.ExtensionId);
            }
            if (matched.Count != _verified.Count) throw new AutomationConflictException();
        }

    }

    internal static void Require(AutomationScript script, ExtensionManifest manifest)
    {
        if (manifest.ExtensionId != script.ExtensionId) throw new IOException("automation_extension_unbound");
        var policy = manifest.Specialized?.InstancePolicy;
        if (policy is null) return;
        if (policy.RequiresConfigurationSync && !script.UpdateConfigurationAtFinish ||
            script.Target is { } target && (target.Kind == AutomationTargetKind.Android && !policy.SupportsAndroid ||
                target.Pc is { } pc && policy.SelfManagedPcLaunch &&
                    (target.LaunchByHost || target.WaitSeconds != 0 || !pc.Arguments.IsEmpty)))
            throw new AutomationDefinitionException("automation_specialized_policy_conflict");
    }
}
