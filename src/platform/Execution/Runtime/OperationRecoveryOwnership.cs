using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Execution;

public sealed class OperationRecoveryOwnership(NexusStateDatabase database) : IRecoveryExecutionOwnership
{
    private Guid? _executing;
    private readonly OperationWriterStore _writers = new(database);

    public WriterStopObservation Observe(Guid journalId) => _writers.Observe(journalId, _executing);

    public IDisposable Begin(IReadOnlyList<RegisteredJournal> journals)
    {
        if (_executing.HasValue) throw new InvalidOperationException("recovery_execution_already_owned");
        VerifyRecoverable(journals);
        var current = JournalWriterRegistration.CurrentWriter with { WriterId = Guid.NewGuid() };
        database.Write((connection, transaction) =>
        {
            foreach (var journal in journals.Where(item => item.Phase is not (JournalPhase.Committed or JournalPhase.Quarantined)))
                JournalWriterRegistration.Insert(connection, transaction, journal.JournalId, current);
            return true;
        }, false);
        _executing = current.WriterId;
        return new Lease(this);
    }

    internal void VerifyRecoverable(IReadOnlyList<RegisteredJournal> journals)
    {
        foreach (var journal in journals.Where(item => item.Phase is not (JournalPhase.Committed or JournalPhase.Quarantined)))
        {
            if (Observe(journal.JournalId) is { IsComplete: true, State: WriterState.Stopped }) continue;
            // A stopped execution owner permits metadata isolation, never an unproven physical restoration.
            if (CanIsolateExecution(journal) && _writers.ObserveCreators(journal.JournalId, _executing)
                    is { IsComplete: true, State: WriterState.Stopped }) continue;
            throw new IOException("startup_journal_writer_stop_unconfirmed");
        }
    }

    private bool CanIsolateExecution(RegisteredJournal journal)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT j.journal_id FROM main.operation_journals j JOIN main.operations o ON o.operation_id=j.operation_id " +
            "WHERE j.journal_id=$id AND j.operation_kind='runAttempt' AND o.operation_kind='execution.start' AND o.initial_journal_id=j.journal_id " +
            "UNION SELECT p.journal_id FROM main.configuration_run_resources r JOIN main.configuration_run_sessions s USING(session_id) " +
            "JOIN main.operation_journals c ON c.journal_id=r.journal_id JOIN main.operation_journals p ON p.journal_id=s.parent_journal_id " +
            "JOIN main.operations o ON o.operation_id=p.operation_id WHERE r.journal_id=$id AND c.operation_kind='configExchange' " +
            "AND p.operation_kind='runAttempt' AND o.operation_kind='execution.start' AND o.initial_journal_id=p.journal_id;";
        command.Parameters.AddWithValue("$id", journal.JournalId.ToString("D"));
        if (command.ExecuteScalar() is not string parent) return false;
        var instance = new InstanceRoot(new()).OpenExisting(database.RuntimeRoot);
        var state = AttemptWriterState.Read(instance, database, new(), Guid.Parse(parent));
        return state.Total.Steps.All(step => step.Target is null && step.Adapter is null && step.Hooks is not { Count: > 0 }) &&
            ExecutionCaptureCodec.Read(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256).IsEmpty &&
            PreviewDomainCodec.Read(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256).IsEmpty;
    }

    private sealed class Lease(OperationRecoveryOwnership owner) : IDisposable
    {
        public void Dispose() => owner._executing = null;
    }
}
