using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage.Notifications;

internal static class NotificationDispatchLedger
{
    internal static NotificationDeliveryTransition? Read(SqliteConnection connection, SqliteTransaction? transaction,
        Guid operationId)
    {
        using var read = DatabaseConnections.Command(connection, transaction, """
            SELECT d.state,d.queued_json,d.sending_json,d.terminal_json,d.receipt_json,o.receipt_json,d.sha256,o.request_digest
            FROM notification_deliveries d LEFT JOIN operation_deduplication o ON o.operation_id=d.operation_id
            WHERE d.operation_id=$0;
            """, operationId.ToString("D"));
        using var row = read.ExecuteReader();
        if (!row.Read()) throw Invalid();
        NotificationDeliveryTransition? previous = null;
        string? last = null;
        for (var index = 1; index <= 3; index++)
        {
            if (row.IsDBNull(index)) continue;
            last = row.GetString(index);
            var next = NotificationCatalogCodec.Decode<NotificationDeliveryTransition>(Encoding.UTF8.GetBytes(last));
            if (next.OperationId != operationId || Column(next.State) != (index == 1 ? "queued_json" : index == 2 ? "sending_json" : "terminal_json"))
                throw Invalid();
            NotificationDeliveryStates.RequireSuccessor(previous, next);
            previous = next;
        }
        if (previous is null)
        {
            if (!row.IsDBNull(4) || !row.IsDBNull(5)) throw Invalid();
            return null;
        }
        if (row.IsDBNull(4) || row.IsDBNull(5) || row.IsDBNull(7) || last != row.GetString(4) ||
            last != row.GetString(5) || row.GetString(6) != row.GetString(7) || State(previous.State) != row.GetString(0))
            throw Invalid();
        return previous;
    }

    internal static void Append(SqliteConnection connection, SqliteTransaction transaction, NotificationDeliverySnapshot delivery,
        NotificationDeliveryTransition transition)
    {
        var previous = Read(connection, transaction, transition.OperationId);
        if (previous == transition) return;
        NotificationDeliveryStates.RequireSuccessor(previous, transition);
        var id = delivery.Document.OperationId.ToString("D");
        if (transition.OperationId != delivery.Document.OperationId) throw Invalid();
        var json = Encoding.UTF8.GetString(NotificationCatalogCodec.Encode(transition));
        var subject = delivery.Document.SubjectId;
        var digest = delivery.Reference.Sha256;
        if (previous is null)
            DatabaseConnections.Execute(connection, transaction, """
                INSERT INTO main.operation_deduplication(subject,operation_id,request_digest,receipt_json) VALUES($0,$1,$2,$3);
                """, subject, id, digest, json);
        else if (DatabaseConnections.Execute(connection, transaction, """
                 UPDATE main.operation_deduplication SET receipt_json=$3 WHERE subject=$0 AND operation_id=$1 AND request_digest=$2;
                 """, subject, id, digest, json) != 1)
            throw Invalid();

        if (DatabaseConnections.Execute(connection, transaction, $"""
            UPDATE main.notification_deliveries SET state=$1,updated_at=$2,{Column(transition.State)}=$3,receipt_json=$3 WHERE operation_id=$0;
            """, id, State(transition.State), DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture), json) != 1)
            throw Invalid();
    }

    internal static string State(NotificationDeliveryState state) => state switch
    {
        NotificationDeliveryState.Queued => "Pending",
        NotificationDeliveryState.Sending => "Sending",
        NotificationDeliveryState.Succeeded => "Sent",
        NotificationDeliveryState.Failed => "Failed",
        NotificationDeliveryState.Unknown => "Unknown",
        NotificationDeliveryState.Skipped => "Skipped",
        _ => throw Invalid()
    };

    private static string Column(NotificationDeliveryState state) => state switch
    {
        NotificationDeliveryState.Queued => "queued_json",
        NotificationDeliveryState.Sending => "sending_json",
        _ => "terminal_json"
    };

    private static IOException Invalid() => new("notification_dispatch_receipt_unbound");
}
