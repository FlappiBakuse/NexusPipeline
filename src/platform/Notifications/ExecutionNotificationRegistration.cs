using System.Runtime.Versioning;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Notifications;

[SupportedOSPlatform("windows")]
public sealed class ExecutionNotificationRegistration : IAttemptTerminalObserver
{
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly ContractReader _contracts;
    private readonly InstanceLease _lease;
    private readonly ExecutionRunFinality _finality;

    public ExecutionNotificationRegistration(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        InstanceLease lease, ExecutionRunFinality finality)
    {
        lease.VerifyHeld(instance);
        if (instance.InstanceId != database.InstanceId || database.RuntimeRoot != instance.RuntimeRoot ||
            !StringComparer.OrdinalIgnoreCase.Equals(database.DatabasePath, DatabaseLayout.RuntimePath(instance)))
            throw NotificationReceiptCodec.Invalid();
        finality.RequireDatabase(database);
        _instance = instance; _database = database; _contracts = contracts; _lease = lease; _finality = finality;
    }

    public void OnCommitted(AttemptReceipt receipt)
    {
        ArgumentNullException.ThrowIfNull(receipt);
        _lease.VerifyHeld(_instance);
        if (Existing(receipt)) return;
        var source = ExecutionNotificationSource.ReadActual(_instance, _database, _contracts, _finality, receipt);
        if (source is null) return;
        for (var count = 0; count < 3; count++)
        {
            if (Existing(receipt)) return;
            try
            {
                using var prepared = PreparedNotificationReceipt.Capture(_instance, _database, _contracts, source);
                var accepted = prepared.Accept(_database, _lease);
                using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
                using var transaction = DatabaseConnections.BeginRead(connection);
                var saved = new NotificationReceiptCodec(_instance, _database, _contracts).Read(accepted, connection, transaction);
                if (saved.Document.Receipt != receipt) throw NotificationReceiptCodec.Invalid();
                transaction.Commit();
                return;
            }
            catch (Exception error) when (count < 2 &&
                (error is NotificationTaskException { Message: "notification_revision_conflict" } ||
                 error is InvalidOperationException { Message: "notification_revision_conflict" })) { }
        }
        throw new IOException("notification_registration_conflict");
    }

    internal bool HasPending()
    {
        _lease.VerifyHeld(_instance);
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.run_records r INNER JOIN main.attempt_receipts a ON a.attempt_id=r.attempt_id " +
            "LEFT JOIN main.notification_receipt_sources s ON s.attempt_id=r.attempt_id WHERE s.attempt_id IS NULL);";
        return (long)command.ExecuteScalar()! != 0;
    }

    public int ReconcilePending(int limit, CancellationToken cancellation)
    {
        _lease.VerifyHeld(_instance);
        if (limit is < 1 or > 200) throw new ArgumentOutOfRangeException(nameof(limit));
        var attempts = new List<Guid>();
        using (var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT r.attempt_id FROM main.run_records r INNER JOIN main.attempt_receipts a ON a.attempt_id=r.attempt_id " +
                "LEFT JOIN main.notification_receipt_sources s ON s.attempt_id=r.attempt_id " +
                "WHERE s.attempt_id IS NULL ORDER BY r.run_id LIMIT $limit;";
            command.Parameters.AddWithValue("$limit", limit);
            using var row = command.ExecuteReader();
            while (row.Read()) attempts.Add(Guid.ParseExact(row.GetString(0), "D"));
        }
        foreach (var attempt in attempts)
        {
            cancellation.ThrowIfCancellationRequested();
            var receipt = new AttemptReceiptStore(_database).Read(attempt) ?? throw NotificationReceiptCodec.Invalid();
            using var reads = new NotificationAttemptReads(_instance, _database, _contracts, _lease);
            reads.HoldJournal(receipt.JournalId);
            OnCommitted(receipt);
        }
        return attempts.Count;
    }

    private bool Existing(AttemptReceipt receipt)
    {
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var reference = NotificationReceiptRows.Find(connection, transaction, receipt.Facts.AttemptId);
        if (reference is null) return false;
        var saved = new NotificationReceiptCodec(_instance, _database, _contracts).Read(reference, connection, transaction);
        if (saved.Document.Receipt != receipt) throw NotificationReceiptCodec.Invalid();
        transaction.Commit();
        return true;
    }
}
