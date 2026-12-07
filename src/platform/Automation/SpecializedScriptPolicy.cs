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
    internal static IDisposable? HoldAndRequire(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        PayloadApplyRoots? roots, IEnumerable<AutomationScript> scripts)
    {
        Listings? listings = null;
        try
        {
            foreach (var script in scripts.Where(script => script.Kind == AutomationKind.Specialized))
            {
                listings ??= new(instance, database, contracts, roots ?? throw new IOException("automation_extension_roots_required"));
                Require(script, listings.ReadCurrent(script.ExtensionId!));
            }
            return listings;
        }
        catch { listings?.Dispose(); throw; }
    }

    internal static Listings? Capture(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        PayloadApplyRoots? roots, string[] extensionIds)
    {
        if (extensionIds.Length == 0) return null;
        var listings = new Listings(instance, database, contracts, roots ?? throw new IOException("automation_extension_roots_required"));
        try
        {
            foreach (var extensionId in extensionIds) _ = listings.ReadCurrent(extensionId);
            return listings;
        }
        catch { listings.Dispose(); throw; }
    }

    internal static void RequireReorderInside(SqliteConnection connection, SqliteTransaction transaction,
        IEnumerable<AutomationScript> scripts, Listings? listings)
    {
        var specialized = scripts.Where(script => script.Kind == AutomationKind.Specialized);
        if (listings is not null) listings.RequireCurrentInside(connection, transaction, specialized);
        else if (specialized.Any()) throw new AutomationConflictException();
    }

    internal sealed class Listings(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        PayloadApplyRoots roots) : IDisposable
    {
        private readonly ExtensionInstallations _installed = new(database, contracts, roots);
        private readonly Dictionary<ExtensionInstalledMetadata, (TreeReadLease Tree, ExtensionManifest Manifest)> _verified = [];
        private readonly List<TreeReadLease> _held = [];

        internal ExtensionManifest ReadCurrent(string extensionId)
        {
            if (database.InstanceId != instance.InstanceId) throw new IOException("automation_extension_instance_unbound");
            var installed = _installed.ReadRuntime(extensionId);
            if (installed?.Metadata.IsInstalled != true) throw new IOException("automation_extension_missing");
            if (_verified.TryGetValue(installed.Metadata, out var listing))
            {
                listing.Tree.RequireNamespace(default);
                return listing.Manifest;
            }
            listing = ExtensionDetailsReader.HoldListing(installed, contracts);
            _held.Add(listing.Tree);
            _verified.Add(installed.Metadata, listing);
            return listing.Manifest;
        }

        internal void RequireCurrentInside(SqliteConnection connection, SqliteTransaction transaction, IEnumerable<AutomationScript> scripts)
        {
            var evidence = _verified.ToDictionary(item => item.Key.ExtensionId, StringComparer.Ordinal);
            foreach (var listing in evidence.Values)
            {
#if NEXUS_FAST_BUILD
                if (FastExtensionPayloads.ForApplication(roots.HostPayloadRoot, contracts).TryGetValue(listing.Key.ExtensionId, out var development))
                {
                    if (development.Evidence.Metadata != listing.Key) throw new IOException("extension_installed_evidence_changed");
                    listing.Value.Tree.RequireNamespace(default);
                    continue;
                }
#endif
                if (ExtensionInstalledRows.ReadCurrentMetadata(connection, transaction, listing.Key.ExtensionId) != listing.Key)
                    throw new IOException("extension_installed_evidence_changed");
            }
            var matched = new HashSet<string>(StringComparer.Ordinal);
            foreach (var script in scripts)
            {
                if (!evidence.TryGetValue(script.ExtensionId!, out var listing)) throw new AutomationConflictException();
                Require(script, listing.Value.Manifest);
                matched.Add(listing.Key.ExtensionId);
            }
            if (matched.Count != evidence.Count) throw new AutomationConflictException();
        }

        public void Dispose()
        {
            for (var index = _held.Count - 1; index >= 0; index--) _held[index].Dispose();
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
