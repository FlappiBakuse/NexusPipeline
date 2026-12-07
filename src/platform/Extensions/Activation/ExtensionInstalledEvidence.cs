using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

internal sealed record BoundExtensionInstallation(ExtensionInstalledMetadata Metadata,
    ExtensionInstalledFootprint Footprint, BoundExtensionPayload Operation);

internal sealed record RuntimeExtensionEvidence(ExtensionInstalledMetadata Metadata, string TargetPath,
    PhysicalObjectIdentity ParentIdentity, ArchivedFileTree Tree)
{
    internal static RuntimeExtensionEvidence FromInstallation(BoundExtensionInstallation installation) =>
        new(installation.Metadata, installation.Footprint.TargetPath, installation.Footprint.ParentIdentity, installation.Footprint.Payload);
}

internal sealed class ExtensionInstalledEvidence(RuntimeInstance instance, NexusStateDatabase database,
    ContractReader contracts, PayloadApplyRoots roots)
{
    internal RuntimeExtensionEvidence? ReadRuntime(string extensionId)
    {
#if NEXUS_FAST_BUILD
        if (FastExtensionPayloads.ForApplication(roots.HostPayloadRoot, contracts).TryGetValue(extensionId, out var development))
            return development.Evidence;
#endif
        return ReadCurrent(extensionId) is { } installation ? RuntimeExtensionEvidence.FromInstallation(installation) : null;
    }

    internal BoundExtensionInstallation? ReadCurrent(string extensionId)
    {
        ExtensionInstalledMetadata? saved;
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
        using (var transaction = DatabaseConnections.BeginRead(connection))
        {
            saved = ExtensionInstalledRows.ReadCurrentMetadata(connection, transaction, extensionId);
            transaction.Commit();
        }
        if (saved is null) return null;
        var bound = new ExtensionPayloadBinding(instance, database, contracts, roots).Read(saved.JournalId, null);
        if (bound.Registered.Phase != NexusPipeline.Core.Configuration.JournalPhase.Committed ||
            bound.Commit is null || bound.Footprint is null || bound.Commit.Footprint != saved.Footprint ||
            ExtensionPayloadBinding.DerivedInstallation(bound.Plan, bound.Commit, bound.Footprint) != saved)
            throw Invalid();
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
        using (var transaction = DatabaseConnections.BeginRead(connection))
        {
            if (ExtensionInstalledRows.ReadCurrentMetadata(connection, transaction, extensionId) != saved) throw Invalid();
            transaction.Commit();
        }
        return new(saved, bound.Footprint, bound);
    }

    internal InstallationReadLease? ProtectCurrent(string extensionId, InstanceLease lease)
    {
        ExtensionInstalledMetadata? saved;
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
        using (var transaction = DatabaseConnections.BeginRead(connection))
        {
            saved = ExtensionInstalledRows.ReadCurrentMetadata(connection, transaction, extensionId);
            transaction.Commit();
        }
        if (saved is not { IsInstalled: true }) throw Invalid();
        return InstallationReadLease.TryAcquire(instance, database, lease, contracts, roots, saved.JournalId,
            () => ReadCurrent(extensionId)?.Operation ?? throw Invalid());
    }

    private static IOException Invalid() => new("extension_installed_evidence_changed");
}
