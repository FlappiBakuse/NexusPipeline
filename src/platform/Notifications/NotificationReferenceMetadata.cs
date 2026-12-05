using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Notifications;

internal static class NotificationReferenceMetadata
{
    internal static void Visit(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        Action<NotificationReceiptSnapshot, bool> sourceVisit,
        Action<NotificationDeliverySnapshot, NotificationDeliveryTransition> deliveryVisit,
        Action<NotificationWorkSnapshot> workVisit)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        foreach (var item in NotificationReferenceInventory.Pages(connection, transaction, "notification_receipt_sources"))
        {
            var source = new NotificationReceiptCodec(instance, database, contracts).ReadMetadata(item.Reference, connection, transaction, out var next);
            if (source.Document.OperationId != item.OperationId) throw NotificationReceiptCodec.Invalid();
            using var command = NotificationDeliveryRows.Command(connection, transaction,
                "SELECT ordinal,relative_path,size_bytes,sha256 FROM main.notification_receipt_routes WHERE operation_id=$0 ORDER BY ordinal;",
                item.OperationId.ToString("D"));
            using (var rows = command.ExecuteReader())
                while (rows.Read())
                {
                    var reference = new BlobReference(rows.GetString(1), rows.GetInt64(2), rows.GetString(3));
                    var route = new NotificationCatalogCodec(instance).ReadDocument<ReceiptRouteDocument>(reference);
                    if (route.Format != "nexus.notification.receipt-route" || route.Version != 1 ||
                        route.SourceOperationId != item.OperationId || route.Ordinal != rows.GetInt32(0)) throw NotificationReceiptCodec.Invalid();
                }
            sourceVisit(source, next == source.Document.RouteCount);
        }
        foreach (var item in NotificationReferenceInventory.Pages(connection, transaction, "notification_saved_tests"))
        {
            var source = new TaskTestCodec(instance, database).Read(item.Reference, connection, transaction);
            if (source.Document.OperationId != item.OperationId) throw TaskTestCodec.Invalid();
        }
        foreach (var item in NotificationReferenceInventory.Pages(connection, transaction, "notification_scheduled_sources"))
        {
            var source = new NotificationScheduledCodec(instance, contracts).Read(item.Reference, connection, transaction, default);
            if (source.Document.OperationId != item.OperationId) throw NotificationScheduledCodec.Invalid();
            workVisit(source);
        }
        foreach (var item in NotificationReferenceInventory.Pages(connection, transaction, "notification_manual_sources"))
        {
            var source = new NotificationManualCodec(instance, contracts).Read(item.Reference, connection, transaction, default);
            if (source.Document.OperationId != item.OperationId) throw NotificationManualCodec.Invalid();
            workVisit(source);
        }
        foreach (var item in NotificationReferenceInventory.Pages(connection, transaction, "notification_deliveries"))
        {
            var delivery = new NotificationDeliveryEvidence(instance, database, contracts).ReadMetadata(item.Reference, connection, transaction, out var transition, null);
            if (delivery.Document.OperationId != item.OperationId) throw NotificationReceiptCodec.Invalid();
            deliveryVisit(delivery, transition);
        }
        NotificationReferenceInventory.RequireNoOrphans(connection, transaction);
        transaction.Commit();
    }
}
