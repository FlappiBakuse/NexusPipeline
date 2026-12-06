using System.Collections.Immutable;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Notifications;

internal sealed record TaskTestAcceptance(BlobReference Source, BlobReference Delivery, bool IsNew);

[SupportedOSPlatform("windows")]
internal sealed class TaskTestService
{
    internal static ImmutableArray<ResourceClaim> AdmissionClaims { get; } =
        [new("notifications:queue", ResourceClaimMode.Mutation), .. NotificationSender.Claims];
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly ContractReader _contracts;
    private readonly InstanceLease _lease;

    internal TaskTestService(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, InstanceLease lease)
    {
        lease.VerifyHeld(instance);
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot ||
            !StringComparer.OrdinalIgnoreCase.Equals(database.DatabasePath, DatabaseLayout.RuntimePath(instance)))
            throw TaskTestCodec.Invalid();
        _instance = instance; _database = database; _contracts = contracts; _lease = lease;
    }

    internal TaskTestAcceptance EnqueueOwned(ResourceOperationLease actualAdmissionRoot,
        ResourceLeaseManager expectedOwner, AcceptedNotificationQueue acceptedQueue, Guid operation, string subject,
        long expectedCatalogRevision, Guid taskId, long expectedTaskRevision)
    {
        _lease.VerifyHeld(_instance);
        var identity = TaskTestCodec.Identity(operation, subject, expectedCatalogRevision, taskId, expectedTaskRevision);
        using var borrow = actualAdmissionRoot.Borrow(expectedOwner, operation, AdmissionClaims);
        using var activityProof = expectedOwner.TryContinueQueue(acceptedQueue, operation).Lease ??
            throw new IOException("notification_queue_unavailable");
        borrow.VerifyHeld();
        var existing = _lease.PublishExecution(() => ReadExisting(identity));
        if (existing is not null) return existing;
        using var prepared = PreparedTaskTest.Capture(_instance, _database,
            operation, subject, expectedCatalogRevision, taskId, expectedTaskRevision);
        return borrow.Use(() => _lease.PublishExecution(() =>
        {
            borrow.VerifyHeld(); _lease.VerifyHeld(_instance);
            if (!acceptedQueue.IsActive) throw new IOException("notification_queue_unavailable");
            var replay = ReadExisting(identity);
            if (replay is not null) return replay;
            _database.Write((connection, transaction) =>
            {
                if (TaskTestRows.Lookup(connection, transaction, identity) is not null)
                    throw new IOException("notification_saved_test_changed");
                prepared.AcceptInside(connection, transaction, DateTimeOffset.UtcNow, _lease.StartupGeneration);
                return true;
            }, false);
            return new TaskTestAcceptance(prepared.Source.Reference, prepared.Delivery.Reference, true);
        }));
    }

    internal TaskTestAcceptance? ReadExisting(OperationIdentity identity)
    {
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var reference = TaskTestRows.Lookup(connection, transaction, identity);
        if (reference is null) return null;
        var source = new TaskTestCodec(_instance, _database).Read(reference, connection, transaction);
        var delivery = ReadDelivery(connection, transaction, TaskTestCodec.DeliveryId(source.Document));
        _ = new NotificationDeliveryEvidence(_instance, _database, _contracts).ReadFromSnapshot(delivery, connection, transaction, null);
        transaction.Commit(); return new(reference, delivery, false);
    }

    internal NotificationTestResult? ReadResult(Guid operationId, string subject)
    {
        _lease.VerifyHeld(_instance);
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        if (OperationRows.ReadOwned(connection, transaction, operationId, subject) is not { Kind: TaskTestCodec.OperationKind } operation)
            return null;
        if (operation.Status != "completed") throw TaskTestCodec.Invalid();
        using var command = NotificationDeliveryRows.Command(connection, transaction,
            """
            SELECT d.operation_id,d.task_id
            FROM main.notification_saved_tests s
            JOIN main.notification_deliveries d ON d.operation_id=s.delivery_operation_id
                AND d.acceptance_id=s.operation_id AND d.source_operation_id=s.operation_id AND d.source_attempt_id IS NULL
            JOIN main.operations o ON o.operation_id=d.operation_id
            WHERE s.operation_id=$0 AND o.subject_id=$1 AND o.operation_kind='notification.delivery';
            """, operationId.ToString("D"), subject);
        Guid deliveryId, taskId;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read() ||
                !Guid.TryParseExact(row.GetString(0), "D", out deliveryId) || deliveryId == Guid.Empty || row.GetString(0) != deliveryId.ToString("D") ||
                !Guid.TryParseExact(row.GetString(1), "D", out taskId) || taskId == Guid.Empty || row.GetString(1) != taskId.ToString("D"))
                throw TaskTestCodec.Invalid();
        }
        var transition = NotificationDeliveryRows.ReadState(connection, transaction, deliveryId);
        transaction.Commit();
        return new(operationId, taskId, transition.State.ToString().ToLowerInvariant(), transition.ProtocolStatusCode);
    }

    private static BlobReference ReadDelivery(SqliteConnection connection, SqliteTransaction transaction, Guid deliveryId)
    {
        using var command = NotificationDeliveryRows.Command(connection, transaction,
            "SELECT relative_path,size_bytes,sha256 FROM main.notification_deliveries WHERE operation_id=$0;",
            deliveryId.ToString("D"));
        using var row = command.ExecuteReader();
        return row.Read() ? new(row.GetString(0), row.GetInt64(1), row.GetString(2)) : throw TaskTestCodec.Invalid();
    }
}
