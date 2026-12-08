using NexusPipeline.Platform.Composition;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal static class ExecutionAttemptProjection
{
    internal static void Synchronize(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, AttemptWriterState state,
        bool verifiedNoEffects, IAttemptPersistenceObserver? observer, AcceptedExecutionAdmission? execution) =>
        SynchronizeCore(instance, database, contracts, state,
            new OperationStateStore(instance, contracts).ReadAllRevisions(state.Journal.JournalId), verifiedNoEffects, observer, execution);

    internal static void SynchronizeFromValidatedRead(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        AttemptWriterState state) =>
        SynchronizeCore(instance, database, contracts, state, state.RequireValidatedRead().History, false, null, null);

    private static void SynchronizeCore(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        AttemptWriterState state, IReadOnlyList<JournalDocument> history, bool verifiedNoEffects,
        IAttemptPersistenceObserver? observer, AcceptedExecutionAdmission? execution)
    {
        using var parsedHistory = new AttemptReadScope(history, state.Total, database.AttemptReads?.Find(state.Journal.JournalId)?.ParsedHistory);
        var tail = history.Where(item => item.Revision > state.Journal.Revision).ToArray();
        if (tail.Length == 0) return;
        var projected = history.Single(item => item.Revision == state.Journal.Revision);
        var previous = WriterIntentCodec.ReadAllJobs(projected.Root, state.Total);
        var previousClose = DispatchIntentCodec.Read(projected.Root, state.Total);
        var admission = StepResultAdmission.Read(instance, contracts, projected, tail);
        var observedAt = DateTimeOffset.UtcNow;
        var budget = execution?.Prepared.TimeBudget.Read();
        database.Write((connection, transaction) =>
        {
            AttemptWriterState.RequireCursor(connection, transaction, state.Journal, state.Gate.State, state.IsExecutionStart);
            var registered = state.Journal;
            var before = projected;
            foreach (var next in tail)
            {
                RetryHookProjection.RequireInside(connection, transaction, state, before, next);
                BindingSkipStore.RequireNewInside(connection, transaction, state, before, next);
                ExecutionInvocationStore.RequireNewInside(connection, transaction, state, before, next);
                var current = WriterIntentCodec.ReadAllJobs(next.Root, state.Total);
                AttemptWriterState.RequireOwnedJobs(next.Root, state.Total, state.Attempt.ExecutionPlan.Sha256);
                foreach (var added in current.Where(item => !previous.Any(prior => prior.JobName == item.JobName)))
                {
                    if (registered.Phase != next.Phase || registered.Phase is not (JournalPhase.Prepared or JournalPhase.Applying))
                        throw new IOException("execution_writer_registration_closed");
                    OperationWriterStore.RegisterAttemptJobInside(connection, transaction, registered, added, state, before);
                }
                var close = DispatchIntentCodec.Read(next.Root, state.Total);
                if (close is not null && previousClose is null) ExecutionCancellationRows.CompleteInside(connection, transaction, close);
                foreach (var item in admission.Where(item => item.Revision == next.Revision))
                    StepResultAdmission.RequireInside(connection, transaction, state, item);
                ExecutionStepAdmission.RequireUndispatchedInside(connection, transaction, state, next);
                AttemptTerminalEvidence.RequireHookResultsInside(connection, transaction, state, next);
                var result = AttemptResultCodec.Read(next.Root, state.Attempt);
                var noEffects = NoEffectReceipt.Recorded(next.Root) || result is { Mode: not "executed" };
                if (next.Phase == JournalPhase.Applied)
                {
                    AttemptTerminalEvidence.RequireCollectedInside(connection, transaction, state, next);
                    if (registered.Phase == JournalPhase.Quarantined)
                        AttemptTerminalEvidence.RequireRestoredInside(connection, transaction, state, requireCompletedGroups: false, allowUnregistered: false, stepId: null);
                }
                if (next.Phase == JournalPhase.Committed)
                {
                    if (noEffects && !verifiedNoEffects || result is null && !noEffects) throw new IOException("attempt_recorded_commit_unverified");
                    if (noEffects) JournalEffectGate.Require(connection, transaction, next.JournalId, EffectGateState.Sealed, false);
                    else AttemptTerminalEvidence.RequireCollectedInside(connection, transaction, state, next);
                    if (result is not null) AttemptTerminalEvidence.RequireRestoredInside(connection, transaction, state,
                        allowUnregistered: result.Mode != "executed", requireCompletedGroups: true, stepId: null);
                    var facts = result?.Facts ?? NoEffectReceipt.Facts(state.Attempt);
                    AttemptReceiptStore.ProjectInside(connection, transaction, state.Attempt, next, facts);
                    if (execution is not null && budget is not null)
                        WriteTiming(connection, transaction, instance, state, next, execution, facts, budget, observedAt);
                }
                ExecutionBindingSuccesses.Project(connection, transaction, state, next, history);
                var updated = registered with { Revision = next.Revision, Phase = next.Phase };
                new OperationRecoveryStore(database).AdvanceInside(connection, transaction, updated, registered.Revision,
                    noEffects && verifiedNoEffects ? new(true, false, false, false) : null,
                    hasVerifiedRecoveryEvidence: registered.Phase == JournalPhase.Quarantined && next.Phase == JournalPhase.Applied);
                registered = updated; previous = current; previousClose = close; before = next;
            }
            return true;
        }, false);
        foreach (var next in tail)
        {
            if (next.Phase == JournalPhase.Committed) observer?.Reached(AttemptPersistencePoint.AttemptReceiptCommitted, next.JournalId, next.Revision, next.Phase);
            observer?.Reached(AttemptPersistencePoint.SqlProjectionCommitted, next.JournalId, next.Revision, next.Phase);
        }
    }

    private static void WriteTiming(Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction,
        RuntimeInstance instance, AttemptWriterState state, JournalDocument document, AcceptedExecutionAdmission execution,
        AttemptFacts facts, ExecutionBudgetSnapshot budget, DateTimeOffset endedAt)
    {
        using var start = DatabaseConnections.Command(connection, transaction,
            "SELECT created_at FROM main.operations WHERE operation_id=$0;", execution.Identity.OperationId.ToString("D"));
        var acceptedAt = DateTimeOffset.Parse((string)start.ExecuteScalar()!, System.Globalization.CultureInfo.InvariantCulture);
        var startedAt = facts.Ordinal == 1 ? execution.Prepared.FirstPreparedAtUtc : acceptedAt;
        if (endedAt < acceptedAt || endedAt < startedAt) return;

        var timing = new AttemptTiming(startedAt, endedAt, budget.ConsumedMilliseconds, execution.Prepared.Display?.Mode == "auto");
        timing.Write(connection, transaction, execution.Identity.OperationId);
        var receipt = AttemptResultCodec.Receipt(state.Attempt, document, facts);
        var retry = RetryIntentCodec.Candidate(instance, execution, state, document, receipt, budget, endedAt);
        if (retry is not null) ExecutionRetryRows.InsertInside(connection, transaction, retry, endedAt);
    }
}

public enum AttemptPersistencePoint { AcceptanceCommitted, JournalCreated, GateSealed, JournalFlushed, AttemptReceiptCommitted, SqlProjectionCommitted }

public interface IAttemptPersistenceObserver
{
    void Reached(AttemptPersistencePoint point, Guid journalId, long revision, JournalPhase phase);
}
