using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using System.Collections.Immutable;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Execution;

namespace NexusPipeline.Platform.Maintenance;

public sealed class JournalRecoveryOwnership(NexusStateDatabase database) : IRecoveryExecutionOwnership
{
    private Guid? _executing;
    private NexusStateDatabase Database => database;
    private readonly JournalWriterStore _writers = new(database);

    public WriterStopObservation Observe(Guid journalId) => _writers.Observe(journalId, _executing);

    public void VerifyStopped(IReadOnlyList<RegisteredJournal> journals)
    {
        foreach (var journal in journals.Where(item => item.Phase is not (JournalPhase.Committed or JournalPhase.Quarantined)))
        {
            var observation = Observe(journal.JournalId);
            if (!observation.IsComplete || observation.State != WriterState.Stopped)
                throw new IOException("startup_journal_writer_stop_unconfirmed");
        }
    }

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

    [SupportedOSPlatform("windows")]
    internal MaintenanceStopProof CaptureMaintenanceWriters(RuntimeInstance instance, NexusStateDatabase expected,
        InstanceLease lease, Guid journalId) => MaintenanceStopProof.Capture(this, instance, expected, lease, journalId);

    [SupportedOSPlatform("windows")]
    internal MaintenanceStopProof CaptureMaintenanceFailure(RuntimeInstance instance, NexusStateDatabase expected,
        InstanceLease lease, MaintenanceEffectSession.FailedEffect failure) =>
        MaintenanceStopProof.CaptureFailure(this, instance, expected, lease, failure);

    private sealed record MaintenanceWriterJob(Guid WriterId, string Name, int Session);
    private sealed record MaintenanceWriterSet(ImmutableArray<JournalWriter> Writers,
        ImmutableArray<MaintenanceWriterJob> Jobs)
    {
        internal bool Same(MaintenanceWriterSet other) => Writers.SequenceEqual(other.Writers) && Jobs.SequenceEqual(other.Jobs);
    }

    private static MaintenanceWriterSet ReadMaintenanceWriters(NexusStateDatabase database, Guid journal)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var value = ReadMaintenanceWritersInside(connection, transaction, journal);
        transaction.Commit();
        return value;
    }

    private static MaintenanceWriterSet ReadMaintenanceWritersInside(SqliteConnection connection, SqliteTransaction transaction, Guid journal)
    {
        var registered = OperationRecoveryStore.ReadJournalInside(connection, transaction, journal);
        if (registered.Kind != JournalKind.UpdateApply) throw new IOException("maintenance_recovery_kind_unbound");
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.Parameters.AddWithValue("$journal", journal.ToString("D"));
        command.CommandText = "SELECT writer_id,process_id,created_file_time,image_path,image_sha256,user_sid,elevated " +
            "FROM main.journal_writers WHERE journal_id=$journal ORDER BY writer_id LIMIT 1025;";
        var writers = ImmutableArray.CreateBuilder<JournalWriter>();
        using (var rows = command.ExecuteReader())
            while (rows.Read())
            {
                if (writers.Count >= 1024) throw new IOException("maintenance_recovery_writer_limit");
                writers.Add(new(Guid.ParseExact(rows.GetString(0), "D"), new(rows.GetInt32(1),
                    DateTime.FromFileTimeUtc(rows.GetInt64(2)), rows.GetString(3), rows.GetString(4), rows.GetString(5), rows.GetBoolean(6))));
            }
        if (writers.Count == 0) throw new IOException("maintenance_recovery_writers_missing");
        command.CommandText = "SELECT writer_id,job_name,session_id FROM main.journal_writer_jobs WHERE journal_id=$journal " +
            "ORDER BY writer_id,job_name LIMIT 1025;";
        var jobs = ImmutableArray.CreateBuilder<MaintenanceWriterJob>();
        using (var rows = command.ExecuteReader())
            while (rows.Read())
            {
                if (jobs.Count >= 1024) throw new IOException("maintenance_recovery_job_limit");
                jobs.Add(new(Guid.ParseExact(rows.GetString(0), "D"), rows.GetString(1), rows.GetInt32(2)));
            }
        return new(writers.ToImmutable(), jobs.ToImmutable());
    }

    [SupportedOSPlatform("windows")]
    internal sealed class MaintenanceStopProof
    {
        private readonly JournalRecoveryOwnership _owner;
        private readonly RuntimeInstance _instance;
        private readonly InstanceLease _lease;
        private readonly Guid _journal, _executor;
        private readonly MaintenanceWriterSet _set;
        private readonly MaintenanceEffectSession.FailedEffect? _failure;
        internal HelperFailureFacts? Failure => _failure?.Facts;
        private MaintenanceStopProof(JournalRecoveryOwnership owner, RuntimeInstance instance, InstanceLease lease,
            Guid journal, Guid executor, MaintenanceWriterSet set, MaintenanceEffectSession.FailedEffect? failure)
        { _owner = owner; _instance = instance; _lease = lease; _journal = journal; _executor = executor; _set = set; _failure = failure; }

        [SupportedOSPlatform("windows")]
        internal static MaintenanceStopProof Capture(JournalRecoveryOwnership owner, RuntimeInstance instance,
            NexusStateDatabase expected, InstanceLease lease, Guid journal)
        {
            lease.VerifyHeld(instance);
            if (!ReferenceEquals(owner.Database, expected) || owner._executing is not { } executor ||
                expected.InstanceId != instance.InstanceId || expected.RuntimeRoot != instance.RuntimeRoot ||
                !StringComparer.OrdinalIgnoreCase.Equals(Path.GetFullPath(expected.DatabasePath),
                    DatabaseLayout.RuntimePath(instance))) throw Invalid();
            var before = ReadMaintenanceWriters(expected, journal);
            if (before.Writers.SingleOrDefault(item => item.WriterId == executor)?.Process != JournalWriterRegistration.CurrentWriter.Process)
                throw Invalid();
            var observed = owner.Observe(journal);
            if (!observed.IsComplete || observed.State != WriterState.Stopped || !before.Same(ReadMaintenanceWriters(expected, journal))) throw Invalid();
            return new(owner, instance, lease, journal, executor, before, null);
        }

        internal static MaintenanceStopProof CaptureFailure(JournalRecoveryOwnership owner, RuntimeInstance instance,
            NexusStateDatabase expected, InstanceLease lease, MaintenanceEffectSession.FailedEffect failure)
        {
            failure.Require(instance, expected, lease, failure.JournalId);
            if (!ReferenceEquals(owner.Database, expected) || expected.InstanceId != instance.InstanceId ||
                expected.RuntimeRoot != instance.RuntimeRoot || !StringComparer.OrdinalIgnoreCase.Equals(
                    Path.GetFullPath(expected.DatabasePath), DatabaseLayout.RuntimePath(instance))) throw Invalid();
            var before = ReadMaintenanceWriters(expected, failure.JournalId);
            if (before.Writers.SingleOrDefault(item => item.WriterId == failure.Facts.Writer.WriterId) != failure.Facts.Writer ||
                !before.Jobs.Any(item => item.WriterId == failure.Facts.Writer.WriterId && item.Name == failure.Facts.JobName)) throw Invalid();
            failure.Require(instance, expected, lease, failure.JournalId);
            if (!before.Same(ReadMaintenanceWriters(expected, failure.JournalId))) throw Invalid();
            return new(owner, instance, lease, failure.JournalId, failure.Facts.Writer.WriterId, before, failure);
        }

        internal void RequireInside(SqliteConnection connection, SqliteTransaction transaction, Guid journal)
        {
            _lease.VerifyHeld(_instance);
            _failure?.Require(_instance, _owner.Database, _lease, journal);
            if (journal != _journal || _failure is null && _owner._executing != _executor ||
                !DatabaseConnections.IsBound(connection, DatabaseLayout.RuntimePath(_instance)) ||
                !ReferenceEquals(connection, transaction.Connection) ||
                !_set.Same(ReadMaintenanceWritersInside(connection, transaction, journal))) throw Invalid();
        }
        private static IOException Invalid() => new("maintenance_recovery_writer_stop_unconfirmed");
    }

    private sealed class Lease(JournalRecoveryOwnership owner) : IDisposable
    {
        public void Dispose() => owner._executing = null;
    }
}
