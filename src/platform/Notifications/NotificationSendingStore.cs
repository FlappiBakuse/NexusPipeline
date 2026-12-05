using System.Runtime.Versioning;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Notifications;

[SupportedOSPlatform("windows")]
internal sealed class NotificationSendingStore(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, InstanceLease lease)
{
    internal NotificationDeliveryTransition Claim(NotificationDeliverySnapshot snapshot, NotificationDeliveryNetwork network)
    {
        var sender = NotificationDeliveryOwner.Capture(JournalWriterRegistration.CurrentWriter);
        return lease.PublishExecution(() =>
        {
            using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
            using (var transaction = DatabaseConnections.BeginRead(connection))
            {
                var saved = new NotificationDeliveryEvidence(instance, database, contracts).ReadFromSnapshot(snapshot.Reference, connection, transaction, null);
                if (NotificationDeliveryOrigins.Reference(snapshot.Document) is null)
                    throw new IOException("notification_delivery_registration_required");
                if (snapshot.Document != saved.Document &&
                    !NotificationCatalogCodec.Encode(snapshot.Document).AsSpan().SequenceEqual(NotificationCatalogCodec.Encode(saved.Document)))
                    throw new IOException("notification_delivery_source_unbound");
                transaction.Commit();
            }
            if (lease.OpenState().Recovery.RequiresConfirmation) throw new IOException("notification_state_recovery_required");
            return database.Write((connection, transaction) =>
            {
                _ = NotificationConfigDocument.Read(connection, transaction);
                NotificationDeliveryRows.RequireSaved(connection, transaction, snapshot);
                NotificationDeliveryOrigins.RequireMembership(connection, transaction, snapshot);
                var settings = HostSettingsRows.ReadCurrent(connection, transaction);
                HostSettingsRows.EnsureFrozen(connection, transaction, settings);
                DeliveryNetworkEvidence.RequireCurrent(connection, transaction, instance.InstanceId, network);
                var before = NotificationDeliveryRows.ReadState(connection, transaction, snapshot.Document.OperationId);
                NotificationDeliveryRows.RequireSourceIndex(connection, transaction, before, snapshot.Document.AcceptanceId);
                if (before.State != NotificationDeliveryState.Queued) throw new IOException("notification_delivery_already_claimed");
                var next = new NotificationDeliveryTransition("nexus.notification.delivery-transition", 1,
                    before.OperationId, before.Ordinal + 1, NotificationDeliveryState.Sending, lease.StartupGeneration,
                    sender, "notification_sending", null, network);
                NotificationDeliveryRows.AppendInside(connection, transaction, snapshot, next);
                return next;
            }, durable: true);
        });
    }

    internal void Publish(NotificationDeliverySnapshot snapshot, NotificationDeliveryTransition claimed, NotificationTransportResult outcome)
    {
        lease.VerifyHeld(instance);
        if (claimed.Sender != NotificationDeliveryOwner.Capture(JournalWriterRegistration.CurrentWriter) ||
            claimed.OwnerGeneration != lease.StartupGeneration || claimed.State != NotificationDeliveryState.Sending)
            throw new IOException("notification_delivery_sender_unbound");
        lease.PublishExecution(() =>
        {
            using (var read = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
            using (var snapshotRead = DatabaseConnections.BeginRead(read))
            {
                _ = new NotificationDeliveryEvidence(instance, database, contracts).ReadFromSnapshot(snapshot.Reference, read, snapshotRead, null);
                snapshotRead.Commit();
            }
            return database.Write((connection, transaction) =>
            {
                NotificationDeliveryRows.RequireSaved(connection, transaction, snapshot);
                NotificationDeliveryOrigins.RequireMembership(connection, transaction, snapshot);
                var current = NotificationDeliveryRows.ReadState(connection, transaction, snapshot.Document.OperationId);
                var result = claimed with { Ordinal = claimed.Ordinal + 1, State = outcome.State,
                    ReasonCode = NotificationDeliveryStates.Reason(outcome.State), ProtocolStatusCode = outcome.StatusCode };
                if (current != claimed && current != result) throw new IOException("notification_delivery_sender_unbound");
                NotificationDeliveryRows.AppendInside(connection, transaction, snapshot, result);
                return true;
            }, false);
        });
    }

    internal bool ReconcileStoppedOwner(BlobReference reference)
    {
        lease.VerifyHeld(instance);
        var snapshot = new NotificationDeliveryEvidence(instance, database, contracts).Read(reference);
        NotificationDeliveryTransition prior;
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
            prior = NotificationDeliveryRows.ReadState(connection, null, snapshot.Document.OperationId);
        if (prior.State != NotificationDeliveryState.Sending || prior.Sender is null ||
            WriterStopEvidence.ObserveProcess(prior.Sender.ToProcessIdentity()) != NexusPipeline.Core.Execution.WriterState.Stopped) return false;
        lease.PublishExecution(() =>
        {
            var terminal = prior with { Ordinal = prior.Ordinal + 1, State = NotificationDeliveryState.Unknown,
                OwnerGeneration = lease.StartupGeneration, ReasonCode = NotificationDeliveryStates.Reason(NotificationDeliveryState.Unknown) };
            return database.Write((connection, transaction) =>
            {
                if (NotificationDeliveryRows.ReadState(connection, transaction, prior.OperationId) != prior)
                    throw new IOException("notification_delivery_sender_unbound");
                NotificationDeliveryRows.AppendInside(connection, transaction, snapshot, terminal);
                return true;
            }, false);
        });
        return true;
    }
}
