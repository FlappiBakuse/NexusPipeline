using NexusPipeline.Platform.Composition;
using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Notifications;

internal sealed class NotificationAttemptReads(
    RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, InstanceLease lease) : IDisposable
{
    private readonly HashSet<Guid> _seen = [];
    private readonly List<IDisposable> _held = [];
    private bool _disposed;

    internal void HoldJournal(Guid journal)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        lease.VerifyHeld(instance);
        if (!_seen.Add(journal)) return;
        var held = lease.BindAttemptReads(database).HoldTerminal(instance, database, contracts, journal);
        if (held is not null) _held.Add(held);
    }

    internal void HoldReceipt(BlobReference reference)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        HoldReceipt(reference, connection, transaction);
        transaction.Commit();
    }

    internal void HoldReceipt(BlobReference reference, SqliteConnection connection, SqliteTransaction transaction)
    {
        var receipt = new NotificationReceiptCodec(instance, database, contracts).ReadMetadata(reference, connection, transaction);
        HoldJournal(receipt.Document.Receipt.JournalId);
    }

    internal void HoldDelivery(Guid operation)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT a.journal_id FROM main.notification_deliveries d " +
            "JOIN main.attempt_receipts a ON a.attempt_id=d.source_attempt_id WHERE d.operation_id=$operation;";
        command.Parameters.AddWithValue("$operation", operation.ToString("D"));
        if (command.ExecuteScalar() is string journal) HoldJournal(Guid.Parse(journal));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        for (var index = _held.Count - 1; index >= 0; index--) _held[index].Dispose();
        _held.Clear(); _seen.Clear();
    }
}
