using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Operations;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Runtime.Versioning;
using System.Text.Json;

namespace NexusPipeline.Platform.Maintenance;

public sealed record PayloadAcceptanceResult(OperationAcceptance Acceptance, Guid JournalId, BlobReference Plan);

public sealed class PayloadApplyAcceptance(RuntimeInstance instance, ContractReader contracts, NexusStateDatabase database,
    PayloadApplyRoots roots, IPayloadPersistenceObserver? observer)
{
    public PayloadAcceptanceResult Accept(OperationIdentity operation, FrozenPayloadApply candidate, DateTimeOffset acceptedAt)
    {
        if (database.InstanceId != instance.InstanceId || operation.OperationId != candidate.OperationId)
            throw new IOException("payload_acceptance_identity_unbound");
        var codec = new PayloadPlanCodec(instance, contracts, new(instance, contracts), roots);
        using var prepared = codec.Freeze(candidate);
        var plan = prepared.Plan;
        var registered = new RegisteredJournal(plan.JournalId, plan.OperationId, plan.Kind, JournalPhase.Prepared, 1,
            prepared.Reference.RelativePath, prepared.Reference.Sha256, Array.AsReadOnly(plan.ResourceKeys.Order(StringComparer.Ordinal).ToArray()));
        var effects = PayloadFileIntents.Create(plan, prepared.Reference.Sha256);
        var result = database.Write((connection, transaction) =>
            {
                var update = new UpdateSourceCodec(instance, contracts);
                var origin = update.ReadMetadata(plan.MaintenanceSource ?? throw new IOException("maintenance_update_source_required"), null);
                update.RequireFrozenBinding(origin, plan);
                update.RequireAcceptedInside(connection, transaction, origin);
                return OperationRecoveryStore.AcceptPreparedInside(connection, transaction, operation, registered,
                    effects, acceptedAt, null, JournalWriterRegistration.CurrentWriter);
            }, false);
        if (!result.Acceptance.IsNew)
        {
            var original = new OperationRecoveryStore(database).ReadJournal(result.JournalId);
            var reference = RuntimePayloadStore.PlanReference(instance, original.PlanPath, original.PlanDigest);
            _ = codec.Read(reference, original);
            return new(result.Acceptance, original.JournalId, reference);
        }
        observer?.Reached(PayloadPersistencePoint.AcceptanceCommitted, registered.JournalId, 1, JournalPhase.Prepared);
        MaterializeInitial(registered);
        return new(result.Acceptance, registered.JournalId, prepared.Reference);
    }

    internal void MaterializeInitial(RegisteredJournal journal)
    {
        var document = new ExecutionJournal
        {
            Format = "nexus.execution.journal", Version = 1, InstanceId = instance.InstanceId.ToString("D"),
            JournalId = journal.JournalId.ToString("D"), OperationId = journal.OperationId.ToString("D"),
            OperationKind = "updateApply",
            Phase = "prepared", Revision = 1, PlanPath = journal.PlanPath, PlanDigest = journal.PlanDigest,
            UpdatedAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'"), ResourceKeys = journal.ResourceKeys,
            Participants = [], Receipts = []
        };
        new OperationStateStore(instance, contracts).Create(JsonSerializer.SerializeToUtf8Bytes(document));
        observer?.Reached(PayloadPersistencePoint.JournalCreated, journal.JournalId, 1, JournalPhase.Prepared);
    }
}

internal static class PayloadFileIntents
{
    internal static IReadOnlyList<FileEffect> Create(FrozenPayloadApply plan, string planDigest)
    {
        FileEffect Effect(string step, FileEffectAction action) => new(plan.JournalId, step, action, FileEffectState.Pending, planDigest, null);
        return plan.Action switch
        {
            PayloadAction.Install => [Effect("install-candidate", FileEffectAction.InstallCandidate)],
            PayloadAction.Upgrade => [Effect("preserve-original", FileEffectAction.PreserveOriginal), Effect("install-candidate", FileEffectAction.InstallCandidate)],
            PayloadAction.Remove => [],
            _ => throw new IOException("payload_action_unrecognized")
        };
    }
}
