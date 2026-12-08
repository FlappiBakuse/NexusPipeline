using NexusPipeline.Platform.Composition;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Configuration;

namespace NexusPipeline.Platform.Execution;

internal static class AttemptResourceClaims
{
    internal static void VerifyScope(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        IReadOnlyList<RegisteredJournal> journals)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        foreach (var batch in journals.Chunk(128))
        {
            var claims = OperationRecoveryStore.ReadClaimsBatch(connection, transaction, batch.Select(item => item.JournalId).ToArray());
            foreach (var journal in batch)
            {
                if (journal.Kind == JournalKind.RunAttempt) VerifyAttempt(instance, database, contracts, journal, claims[journal.JournalId]);
                else if (journal.Kind is JournalKind.ConfigEdit or JournalKind.ConfigExchange)
                    ConfigurationJournalBinding.RequireResourceClaims(instance, contracts, journal, claims[journal.JournalId]);
                else throw new IOException("journal_resource_claim_kind_invalid");
            }
        }
    }

    internal static void VerifyAttempt(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        RegisteredJournal journal, IReadOnlyDictionary<string, ResourceClaimMode>? actual)
    {
        actual ??= OperationRecoveryStore.ReadClaims(database, journal.JournalId);
        var blobs = new RuntimePayloadStore(instance, contracts);
        var reference = RuntimePayloadStore.PlanReference(instance, journal.PlanPath, journal.PlanDigest);
        if (database.AttemptReads?.Find(journal.JournalId)?.ReadPlanMetadata(journal, reference) is { } owned)
        {
            VerifyAttempt(journal, owned.Plan, owned.Total, actual);
            return;
        }
        using var bound = new AttemptPlanCodec(instance, contracts, blobs).ReadBound(reference);
        VerifyAttempt(journal, bound.Plan, bound.Total, actual);
    }

    internal static void VerifyAttempt(RegisteredJournal journal, RunAttemptPlan attempt, ExecutionPlan total,
        IReadOnlyDictionary<string, ResourceClaimMode> actual)
    {
        var claims = ExecutionPlanResources.Claims(total);
        if (journal.Kind != JournalKind.RunAttempt || attempt.OperationId != journal.OperationId.ToString("D") ||
            attempt.JournalId != journal.JournalId.ToString("D") || !claims.Select(claim => claim.ResourceKey).SequenceEqual(journal.ResourceKeys) ||
            claims.Length != actual.Count || claims.Any(claim => !actual.TryGetValue(claim.ResourceKey, out var mode) || mode != claim.Mode))
            throw new IOException("journal_resource_claims_unbound");
    }
}
