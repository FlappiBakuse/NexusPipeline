using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

public sealed class LogCatalogProjection(RuntimeInstance instance, NexusStateDatabase database,
    ContractReader contracts, InstanceLease lease) : IAttemptTerminalObserver
{
    public void OnCommitted(AttemptReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt); lease.VerifyHeld(instance);
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot ||
            !StringComparer.OrdinalIgnoreCase.Equals(database.DatabasePath, DatabaseLayout.RuntimePath(instance)))
            throw LogCatalogRows.Invalid();
        lease.PublishExecution(() =>
        {
            var expected = new ExecutionLogReader(instance, database, contracts).CaptureCatalog(receipt);
            database.Write((connection, transaction) =>
            {
                LogCatalogRows.PublishInside(connection, transaction, expected);
                foreach (var item in expected.Index) RunLogIndex.Index(connection, transaction, item);
                return true;
            }, false);
        });
    }
}

internal static class LogCatalogInventory
{
    internal static void VerifyCatalog(NexusStateDatabase database)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.execution_log_entries e LEFT JOIN main.execution_log_catalog c " +
            "ON c.attempt_id=e.attempt_id WHERE c.attempt_id IS NULL) OR EXISTS(SELECT 1 FROM main.execution_log_catalog c " +
            "LEFT JOIN main.attempt_receipts a ON a.attempt_id=c.attempt_id LEFT JOIN main.operation_journals j ON j.journal_id=a.journal_id " +
            "WHERE j.operation_kind IS NULL OR j.operation_kind<>'runAttempt' OR j.phase<>'committed');";
        if ((long)command.ExecuteScalar()! != 0) throw LogCatalogRows.Invalid();
    }

    internal static void VerifyAttempt(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, AttemptWriterState state)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.execution_log_catalog WHERE attempt_id=$attempt);";
        command.Parameters.AddWithValue("$attempt", state.Attempt.AttemptId);
        if ((long)command.ExecuteScalar()! == 0) return;
        var receipt = AttemptReceiptStore.ReadInside(connection, transaction, Guid.Parse(state.Attempt.AttemptId)) ?? throw LogCatalogRows.Invalid();
        var original = new ExecutionLogReader(instance, database, contracts).CaptureValidatedCatalog(receipt, state);
        LogCatalogRows.RequireSaved(connection, transaction, original);
        transaction.Commit();
    }
}
