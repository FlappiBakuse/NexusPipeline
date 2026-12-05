using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Core.Configuration;

namespace NexusPipeline.Platform.Execution;

internal sealed class ExecutionSqlScope(NexusStateDatabase database) : IDisposable
{
    private StableDirectoryLease? _directory;
    private FileStream? _file;
    private SqliteConnection? _connection;
    private bool _disposed;

    internal T Read<T>(NexusStateDatabase requestedDatabase, Func<SqliteConnection, T> read)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!ReferenceEquals(database, requestedDatabase)) throw new IOException("execution_sql_scope_unbound");
        if (_connection is null)
        {
            try
            {
                _directory = StableDirectoryLease.Acquire(Path.GetDirectoryName(database.DatabasePath)!);
                // Pin the actual file without blocking other SQL writers or allowing a pathname replacement.
                _file = new(database.DatabasePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                _ = PhysicalObjectIdentity.Read(_file.SafeFileHandle);
                _connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
            }
            catch { Dispose(); throw; }
        }
        // The callback ends every command/reader. No transaction or SQL result survives this call.
        return read(_connection);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _connection?.Dispose(); }
        finally { try { _file?.Dispose(); } finally { _directory?.Dispose(); } }
    }
}

internal static class ExecutionJournalEffectGate
{
    internal static EffectGateSnapshot EnterExecution(this JournalEffectGate gate, AttemptWriterState state, string stepId, string role)
        => gate.EnterVerified(state.Journal, state.Gate.Revision, (connection, transaction) =>
        {
            AttemptWriterState.RequireCursor(connection, transaction, state.Journal, EffectGateState.Unentered, true);
            ExecutionStepAdmission.RequireOpenRoles(state.Total, state.Jobs, stepId, role, state.Latest.Root);
            ExecutionStepAdmission.RequireJobsInside(connection, transaction, state.Journal.JournalId, state.AllJobs);
        });
}
