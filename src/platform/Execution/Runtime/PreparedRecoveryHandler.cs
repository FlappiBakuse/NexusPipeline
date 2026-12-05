using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

public sealed class PreparedRecoveryHandler(RuntimeInstance instance, ContractReader contracts, NexusStateDatabase database,
    Func<Guid, AttemptWriterObservation> writers, IAttemptPersistenceObserver? observer, InstanceLease? executionLease) : IJournalRecoveryHandler
{
    public JournalKind Kind => JournalKind.RunAttempt;

    public IJournalRecoveryWork Prepare(RegisteredJournal journal)
    {
        if (database.InstanceId != instance.InstanceId || journal.Kind != Kind) throw new IOException("attempt_recovery_identity_unbound");
        var frozen = journal with { ResourceKeys = Array.AsReadOnly(journal.ResourceKeys.ToArray()) };
        Verify(frozen);
        return new Work(() =>
        {
            Verify(frozen);
            if (!new OperationStateStore(instance, contracts).Exists(frozen.JournalId))
                new RunAttemptAcceptance(instance, contracts, database, observer).MaterializeInitial(frozen, AttemptPreparedBinding.ReadPlan(instance, contracts, frozen, null));
            ExecutionCancellationStore.ResumeAccepted(instance, database, contracts, frozen.JournalId, executionLease, null);
            var state = AttemptWriterState.Read(instance, database, contracts, frozen.JournalId);
            if (state.IsExecutionStart && state.Gate.State == EffectGateState.Entered)
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                new AttemptTerminalStore(instance, database, contracts,
                    executionLease ?? throw new IOException("runtime_exclusive_lease_required"), null).ReconcileNonterminal(frozen.JournalId);
                return new EnteredAttemptRecovery(new EnteredRecoverySession(instance, database, contracts,
                    executionLease ?? throw new IOException("runtime_exclusive_lease_required"), frozen.JournalId, () => writers(frozen.JournalId))).Recover(false);
            }
            if (state.Cancellation?.ReasonCode == DispatchIntentCodec.Reason)
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                var terminal = new AttemptTerminalStore(instance, database, contracts,
                    executionLease ?? throw new IOException("runtime_exclusive_lease_required"), null);
                if (state.Journal.Phase == JournalPhase.Committed) { _ = terminal.CommitPreparedCancellation(frozen.JournalId, null, null); return JournalRecoveryResult.AlreadyCompleted; }
                terminal.PrepareCancellation(frozen.JournalId);
                if (HasConfigurationGroups(frozen.JournalId))
                {
                    _ = ConfigurationCompletionBinding.Read(instance, database, contracts, frozen.JournalId);
                    return JournalRecoveryResult.PendingConfigurationCompletion;
                }
                _ = terminal.CommitPreparedCancellation(frozen.JournalId, null, null); return JournalRecoveryResult.NotExecuted;
            }
            if (state.IsExecutionStart && state.Cancellation?.ReasonCode is DispatchIntentCodec.InterruptionReason or DispatchIntentCodec.BudgetReason or DispatchIntentCodec.TargetReason)
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                var terminal = new AttemptTerminalStore(instance, database, contracts,
                    executionLease ?? throw new IOException("runtime_exclusive_lease_required"), null);
                var reason = state.Cancellation.ReasonCode;
                var lifecycle = reason == DispatchIntentCodec.BudgetReason ? LifecycleOutcome.Blocked : LifecycleOutcome.Interrupted;
                if (state.Journal.Phase == JournalPhase.Committed)
                { _ = terminal.CommitPreparedStop(frozen.JournalId, lifecycle, reason, null, null); return JournalRecoveryResult.AlreadyCompleted; }
                terminal.PrepareStopped(frozen.JournalId, lifecycle, reason);
                if (HasConfigurationGroups(frozen.JournalId))
                {
                    _ = ConfigurationCompletionBinding.Read(instance, database, contracts, frozen.JournalId);
                    return JournalRecoveryResult.PendingConfigurationCompletion;
                }
                _ = terminal.CommitPreparedStop(frozen.JournalId, lifecycle, reason, null, null); return JournalRecoveryResult.NotExecuted;
            }
            return new PreparedAttemptRecovery(new PreparedRecoverySession(instance, frozen.JournalId, contracts, database,
                () => writers(frozen.JournalId), observer)).Recover();
        });
    }

    private void Verify(RegisteredJournal expected)
    {
        var snapshot = new OperationRecoveryStore(database).ReadSnapshot(expected.JournalId);
        RecoveryRegistryPolicy.Verify(snapshot);
        var actual = snapshot.Journals.Single(item => item.JournalId == expected.JournalId);
        if (actual.OperationId != expected.OperationId || actual.Kind != expected.Kind || actual.Phase != expected.Phase || actual.Revision != expected.Revision ||
            actual.PlanPath != expected.PlanPath || actual.PlanDigest != expected.PlanDigest || !actual.ResourceKeys.SequenceEqual(expected.ResourceKeys))
            throw new IOException("attempt_registration_changed_after_preflight");
        if (new OperationStateStore(instance, contracts).Exists(expected.JournalId))
        {
            _ = AttemptPreparedBinding.Read(instance, contracts, database, expected.JournalId, null);
            return;
        }
        if (expected.Phase != JournalPhase.Prepared || expected.Revision != 1 ||
            snapshot.FileEffects.Any(item => item.JournalId == expected.JournalId)) throw new IOException("missing_attempt_journal_not_initial");
        _ = AttemptPreparedBinding.ReadPlan(instance, contracts, expected, null);
        var gate = new JournalEffectGate(database).Read(expected.JournalId);
        if (gate.Kind != Kind || gate.OperationId != expected.OperationId || gate.PlanDigest != expected.PlanDigest) throw new IOException("missing_attempt_journal_gate_unbound");
    }

    private bool HasConfigurationGroups(Guid journalId)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand(); command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.configuration_run_sessions WHERE parent_journal_id=$parent);";
        command.Parameters.AddWithValue("$parent", journalId.ToString("D")); return (long)command.ExecuteScalar()! != 0;
    }
    private sealed class Work(Func<JournalRecoveryResult> execute) : IJournalRecoveryWork
    {
        public JournalRecoveryResult Execute() => execute();
    }
}
