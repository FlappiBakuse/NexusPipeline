using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Maintenance;

internal sealed class PayloadPreparedProjection(OperationStateStore store, OperationRecoveryStore registry, FileEffectOutbox outbox,
    IPayloadPersistenceObserver? observer)
{
    internal void Synchronize(FrozenPayloadApply plan, BlobReference reference, bool verifiedNoEffects)
    {
        var registered = registry.ReadJournal(plan.JournalId);
        PayloadPreparedBinding.RequireRegistered(plan, reference, registered);
        foreach (var next in store.ReadAfter(plan.JournalId, registered.Revision))
        {
            var recorded = PayloadPreparedBinding.HasUnexecutedReceipt(next.Root);
            if (next.Phase == JournalPhase.Committed && (!recorded || !verifiedNoEffects))
                throw new IOException("payload_recorded_commit_unverified");
            if (recorded && verifiedNoEffects)
            {
                foreach (var effect in outbox.Read(plan.JournalId).Where(item => item.State == FileEffectState.Pending))
                {
                    outbox.Record(plan.JournalId, effect.StepId, effect.State, FileEffectState.NotExecuted, next.Sha256, new(true, false, false, false));
                    observer?.Reached(PayloadPersistencePoint.OutboxCommitted, plan.JournalId, next.Revision, next.Phase);
                }
            }
            registry.Database.Write((connection, transaction) =>
            {
                registry.AdvanceInside(connection, transaction,
                    registered with { Revision = next.Revision, Phase = next.Phase }, next.Revision - 1,
                    recorded && verifiedNoEffects ? new(true, false, false, false) : null, false);
                if (plan.Kind == JournalKind.UpdateApply && (next.Phase is JournalPhase.Committed or JournalPhase.Quarantined))
                    MaintenanceOperationOutcome.ProjectNoEffectInside(connection, transaction, plan, registered.PlanDigest, next.Phase,
                        next.Root.GetProperty("receipts").EnumerateArray().Last().GetProperty("detailCode").GetString()!);
                return true;
            }, false);
            observer?.Reached(PayloadPersistencePoint.SqlProjectionCommitted, plan.JournalId, next.Revision, next.Phase);
        }
    }
}
