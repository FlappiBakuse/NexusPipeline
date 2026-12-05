using NexusPipeline.Platform.Maintenance;
using System.Security.Cryptography;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Records;

internal static class VerifiedRecordRetirement
{

    internal static RecordRetirementDocument ReadProof(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        RecordRetirementFamily currentFamily, BlobReference reference)
    {
        var blobs = new RuntimePayloadStore(instance, contracts);
        var document = RecordRetirementCodec.Read<RecordRetirementDocument>(blobs, reference);
        RecordRetirementCodec.Validate(document, instance.InstanceId);
        var family = RecordRetirementCodec.Read<RecordRetirementFamily>(blobs, document.Family);
        RecordRetirementCodec.Validate(family, instance.InstanceId);
        if (document.RunId != currentFamily.RunId || family.RunId != currentFamily.RunId ||
            Hash(family) != document.Family.Sha256 || Hash(currentFamily) != document.Family.Sha256) throw RecordRetirementCodec.Invalid();
        var cleanup = new CleanupPlanCodec(instance, contracts, blobs, null, null).Read(document.Cleanup);
        if (cleanup.InstanceId != instance.InstanceId || cleanup.OperationId != document.OperationId ||
            cleanup.JournalId != document.CleanupJournalId || !cleanup.Items.Select(item => item.Blob).SequenceEqual(document.Contents))
            throw RecordRetirementCodec.Invalid();
        var unbound = document.Contents.ToHashSet();
        foreach (var item in new RetirementFamilyReader(instance, database, contracts).Candidates(family, document.ContentKind))
        {
            unbound.Remove(item);
            if (unbound.Count == 0) break;
        }
        if (unbound.Count != 0) throw RecordRetirementCodec.Invalid();
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        _ = OperationRecoveryStore.ReadValidatedSnapshotInside(connection, transaction);
        RecordRetirementRows.RequireSavedInside(connection, transaction, document, reference);
        RecordRetirementRows.RequireFamilyInside(connection, transaction, family.RunId, family.Attempts.Length);
        foreach (var item in family.Attempts)
        {
            if (AttemptReceiptStore.ReadInside(connection, transaction, item.Receipt.Facts.AttemptId) != item.Receipt)
                throw RecordRetirementCodec.Invalid();
            RecordRetirementRows.RequireWritersInside(connection, transaction, item);
            if (document.ContentKind == RetirementContentKind.Images)
                RetirementImageEvidence.RequireCatalogInside(connection, transaction, item);
            var registered = OperationRecoveryStore.ReadJournalInside(connection, transaction, item.Receipt.JournalId);
            if (registered.Revision != item.Revision || registered.Phase != NexusPipeline.Core.Configuration.JournalPhase.Committed)
                throw RecordRetirementCodec.Invalid();
        }
        var registeredCleanup = OperationRecoveryStore.ReadJournalInside(connection, transaction, cleanup.JournalId);
        if (registeredCleanup.Kind != NexusPipeline.Core.Configuration.JournalKind.FileCleanup ||
            registeredCleanup.OperationId != cleanup.OperationId || registeredCleanup.PlanPath != document.Cleanup.RelativePath ||
            registeredCleanup.PlanDigest != document.Cleanup.Sha256 ||
            !registeredCleanup.ResourceKeys.SequenceEqual(cleanup.Items.Select(item => CleanupCandidateFiles.ResourceKey(item.Blob)).Order(StringComparer.Ordinal))) throw RecordRetirementCodec.Invalid();
        transaction.Commit(); return document;
    }


    private static string Hash<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(value, RecordRetirementCodec.Options)));
}
