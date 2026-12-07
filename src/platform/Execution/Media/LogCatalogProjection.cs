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
            throw RunLogFile.Invalid();
        lease.PublishExecution(() =>
        {
            var entries = new ExecutionLogReader(instance, database, contracts).CaptureIndex(receipt);
            database.Write((connection, transaction) =>
            {
                foreach (var item in entries) RunLogIndex.Index(connection, transaction, item);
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
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM run_log_files l JOIN attempt_receipts a USING(attempt_id) WHERE l.run_id<>a.run_id);";
        if ((long)command.ExecuteScalar()! != 0) throw RunLogFile.Invalid();
    }
}
