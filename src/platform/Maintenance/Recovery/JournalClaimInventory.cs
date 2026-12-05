using NexusPipeline.Platform.Composition;
using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Runtime.ExceptionServices;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Configuration;

namespace NexusPipeline.Platform.Maintenance;

internal static class JournalClaimInventory
{
    internal static void VerifyInventory(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, PayloadApplyRoots? payloadRoots)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        VerifyScope(instance, database, contracts, OperationRecoveryStore.ReadHistoryInside(connection, transaction, false, ""), payloadRoots, null);
    }

    internal static void VerifyScope(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        IEnumerable<RegisteredJournal> registered, PayloadApplyRoots? payloadRoots,
        IReadOnlyDictionary<Guid, Dictionary<string, ResourceClaimMode>>? capturedClaims)
    {
        using var connection = capturedClaims is null ? DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true) : null;
        using var transaction = connection is null ? null : DatabaseConnections.BeginRead(connection);
        foreach (var batch in registered.Chunk(128))
        {
            var claims = capturedClaims ?? JournalResourceClaims.ReadBatch(connection!, transaction!, batch.Select(item => item.JournalId).ToArray());
            VerifyBatch(instance, database, contracts, batch, journal => Verify(journal, claims[journal.JournalId]));
        }

        void Verify(RegisteredJournal journal, IReadOnlyDictionary<string, ResourceClaimMode> actual)
        {
            if (journal.Kind == JournalKind.RunAttempt)
            {
                VerifyAttempt(instance, database, contracts, journal, actual);
                return;
            }
            if (journal.Kind == JournalKind.ExtensionApply)
            {
                var roots = payloadRoots ?? new PayloadApplyRoots(PhysicalPathPolicy.RuntimeApplicationDirectory(), Path.Combine(instance.RuntimeRoot, "extensions"));
                var reference = RuntimePayloadStore.PlanReference(instance, journal.PlanPath, journal.PlanDigest);
                var payload = new PayloadPlanCodec(instance, contracts, new(instance, contracts), roots).ReadRegistered(reference, journal, out var source);
                if (payload.ExtensionSource is null || source is null) throw new IOException("extension_payload_source_required");
                if (source.Claims.Length != actual.Count || source.Claims.Any(claim =>
                    !actual.TryGetValue(claim.ResourceKey, out var mode) || mode != claim.Mode))
                    throw new IOException("journal_resource_claims_unbound");
                return;
            }
            if (journal.Kind == JournalKind.FileCleanup)
            {
                var roots = payloadRoots ?? new PayloadApplyRoots(PhysicalPathPolicy.RuntimeApplicationDirectory(), Path.Combine(instance.RuntimeRoot, "extensions"));
                var cleanup = CleanupJournalBinding.ReadPlan(instance, contracts, journal, database, roots);
                if (cleanup.ExtensionWork is null && actual.Count != 0) throw new IOException("journal_resource_claim_kind_invalid");
                return;
            }
            if (journal.Kind is not (JournalKind.ConfigEdit or JournalKind.ConfigExchange))
            {
                if (actual.Count != 0) throw new IOException("journal_resource_claim_kind_invalid");
                return;
            }
            var plan = new ConfigurationPlanCodec(instance, new(instance, contracts)).ReadStructure(
                RuntimePayloadStore.PlanReference(instance, journal.PlanPath, journal.PlanDigest));
            var controlled = plan.Editor is not null || plan.Kind == JournalKind.ConfigExchange && plan.RunState is not null && plan.EditPolicy is not null && !plan.PhysicalClaims.IsDefaultOrEmpty;
            var expected = !controlled ? new Dictionary<string, ResourceClaimMode>(StringComparer.Ordinal) :
                journal.ResourceKeys.ToDictionary(key => key, key => key is "automation:definitions" or "runtime:payloads" ? ResourceClaimMode.Reference : ResourceClaimMode.Mutation, StringComparer.Ordinal);
            foreach (var claim in plan.PhysicalClaims)
            {
                if (!expected.ContainsKey(claim.ResourceKey)) throw new IOException("configuration_physical_claims_unregistered");
                expected[claim.ResourceKey] = claim.Mode;
            }
            if (expected.Count != actual.Count || expected.Any(item => !actual.TryGetValue(item.Key, out var mode) || mode != item.Value))
                throw new IOException("journal_resource_claims_unbound");
        }
    }

    private static void VerifyBatch(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        RegisteredJournal[] batch, Action<RegisteredJournal> verify)
    {
        ExceptionDispatchInfo? failure = null;
        Parallel.ForEach(batch, new ParallelOptions { MaxDegreeOfParallelism = 4 },
            () => new HistoryReadScope(instance, database, contracts, false),
            (journal, loop, scope) =>
            {
                try { verify(journal); }
                catch (Exception error)
                {
                    Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(error), null);
                    loop.Stop();
                }
                return scope;
            }, scope => scope.Dispose());
        failure?.Throw();
    }

    internal static void VerifyAttempt(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        RegisteredJournal journal, IReadOnlyDictionary<string, ResourceClaimMode>? actual)
    {
        actual ??= JournalResourceClaims.Read(database, journal.JournalId);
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

