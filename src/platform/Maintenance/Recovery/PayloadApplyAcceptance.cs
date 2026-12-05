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
        if (candidate.Kind == JournalKind.ExtensionApply) throw new IOException("extension_apply_preparation_required");
        return AcceptCore(operation, candidate, acceptedAt, null);
    }

    [SupportedOSPlatform("windows")]
    internal PayloadAcceptanceResult AcceptPrepared(PreparedExtensionPayload candidate, DateTimeOffset acceptedAt) =>
        candidate.UseAcceptance(instance, database, roots, (identity, plan, source) => AcceptCore(identity, plan, acceptedAt, source));

    private PayloadAcceptanceResult AcceptCore(OperationIdentity operation, FrozenPayloadApply candidate,
        DateTimeOffset acceptedAt, ExtensionPayloadSource? source)
    {
        if (database.InstanceId != instance.InstanceId || operation.OperationId != candidate.OperationId)
            throw new IOException("payload_acceptance_identity_unbound");
        var codec = new PayloadPlanCodec(instance, contracts, new(instance, contracts), roots);
        using var prepared = codec.Freeze(candidate);
        var plan = prepared.Plan;
        var registered = new RegisteredJournal(plan.JournalId, plan.OperationId, plan.Kind, JournalPhase.Prepared, 1,
            prepared.Reference.RelativePath, prepared.Reference.Sha256, Array.AsReadOnly(plan.ResourceKeys.Order(StringComparer.Ordinal).ToArray()));
        var effects = PayloadFileIntents.Create(plan, prepared.Reference.Sha256);
        var result = source is null
            ? database.Write((connection, transaction) =>
            {
                var update = new UpdateSourceCodec(instance, contracts);
                var origin = update.ReadMetadata(plan.MaintenanceSource ?? throw new IOException("maintenance_update_source_required"), null);
                update.RequireFrozenBinding(origin, plan);
                update.RequireAcceptedInside(connection, transaction, origin);
                return OperationRecoveryStore.AcceptPreparedInside(connection, transaction, operation, registered,
                    effects, acceptedAt, null, JournalWriterRegistration.CurrentWriter);
            }, false)
            : database.Write((connection, transaction) =>
            {
                if (operation.Kind != "extension.apply" || operation.RequestDigest !=
                    ExtensionApplyRequest.FromSource(source).Identity(operation.OperationId, operation.SubjectId).RequestDigest ||
                    plan.ExtensionSource is null || source.OperationId != operation.OperationId ||
                    source.JournalId != registered.JournalId) throw new IOException("extension_apply_preparation_unbound");
                if (OperationRows.ReadExisting(connection, transaction, operation) is null)
                    PreparedExtensionPayload.RequireCurrentInside(connection, transaction, source);
                return OperationRecoveryStore.AcceptPreparedInside(connection, transaction, operation, registered,
                    effects, acceptedAt, source.Claims, JournalWriterRegistration.CurrentWriter);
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
            OperationKind = journal.Kind == JournalKind.UpdateApply ? "updateApply" : "extensionApply",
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
            PayloadAction.Install when plan.Kind == JournalKind.ExtensionApply &&
                plan.Before.Snapshot.Shape == FileObjectKind.Directory =>
                [Effect("preserve-original", FileEffectAction.PreserveOriginal), Effect("install-candidate", FileEffectAction.InstallCandidate)],
            PayloadAction.Install => [Effect("install-candidate", FileEffectAction.InstallCandidate)],
            PayloadAction.Upgrade => [Effect("preserve-original", FileEffectAction.PreserveOriginal), Effect("install-candidate", FileEffectAction.InstallCandidate)],
            PayloadAction.Remove when plan.Kind == JournalKind.ExtensionApply && plan.Before.Snapshot.Shape != FileObjectKind.Missing =>
                [Effect("preserve-original", FileEffectAction.PreserveOriginal)],
            PayloadAction.Remove => [],
            _ => throw new IOException("payload_action_unrecognized")
        };
    }
}
