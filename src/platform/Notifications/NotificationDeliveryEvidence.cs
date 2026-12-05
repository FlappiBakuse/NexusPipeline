using NexusPipeline.Platform.Composition;
using System.Collections.Immutable;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;
using Microsoft.Data.Sqlite;

namespace NexusPipeline.Platform.Notifications;

internal sealed class NotificationDeliveryEvidence(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
{
    internal NotificationDeliverySnapshot Read(BlobReference reference)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var result = ReadFromSnapshot(reference, connection, transaction, null);
        transaction.Commit();
        return result;
    }

    internal NotificationDeliverySnapshot ReadMetadata(BlobReference reference,
        Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction,
        NotificationCatalogSnapshot? catalog) => ReadMetadata(reference, connection, transaction, out _, catalog);

    internal NotificationDeliverySnapshot ReadMetadata(BlobReference reference,
        Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction,
        out NotificationDeliveryTransition transition,
        NotificationCatalogSnapshot? catalog)
    {
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot)
            throw new IOException("notification_delivery_instance_unbound");
        var snapshot = new NotificationDeliveryCodec(instance).Read(reference, connection, transaction);
        var document = snapshot.Document;
        catalog ??= new NotificationCatalogCodec(instance).Read(document.Catalog);
        if (catalog.Reference != document.Catalog || catalog.Catalog.Revision != document.CatalogRevision || !catalog.Document.Tasks.Contains(document.Task))
            throw new IOException("notification_delivery_catalog_unbound");
        NotificationDeliveryRows.RequireSaved(connection, transaction, snapshot);
        NotificationDeliveryRows.RequireSource(connection, transaction, document);
        var operation = NotificationDeliveryRows.Identity(snapshot);
        transition = NotificationDeliveryRows.ReadState(connection, transaction, document.OperationId);
        NotificationDeliveryRows.RequireSourceIndex(connection, transaction, transition, NotificationDeliveryOrigins.SourceOperation(document));
        if (transition.Network is { } network)
            DeliveryNetworkEvidence.RequireHistorical(connection, transaction, document.InstanceId, network);
        else if (NotificationDeliveryOrigins.Reference(document) is not null && transition.State is not (NotificationDeliveryState.Queued or NotificationDeliveryState.Skipped))
            throw new IOException("notification_delivery_network_unbound");
        var state = transition.State;
        using (var identity = NotificationDeliveryRows.Command(connection, transaction,
            "SELECT subject_id,request_digest,operation_kind,status FROM main.operations WHERE operation_id=$0;",
            document.OperationId.ToString("D")))
        using (var row = identity.ExecuteReader())
            if (!row.Read() || row.GetString(0) != operation.SubjectId || row.GetString(1) != operation.RequestDigest ||
                row.GetString(2) != operation.Kind ||
                row.GetString(3) != (state is NotificationDeliveryState.Queued or NotificationDeliveryState.Sending
                    ? "accepted" : "completed"))
                throw new IOException("notification_delivery_operation_unbound");
        RequireReferenceRows(connection, transaction, document);
        return snapshot;
    }

    internal NotificationDeliverySnapshot ReadFromSnapshot(BlobReference reference,
        Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction,
        ReceiptReadContext? source) => ReadFromSnapshot(reference, connection, transaction, out _, source);

    internal NotificationDeliverySnapshot ReadFromSnapshot(BlobReference reference,
        Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction,
        out NotificationDeliveryTransition transition, ReceiptReadContext? source)
    {
        var snapshot = ReadMetadata(reference, connection, transaction, out transition, source?.Catalog);
        var document = snapshot.Document;
        if (document.Source.Kind == "executionReceipt") RequireExecutionSource(snapshot, connection, transaction, source);
        else new ExplicitSourceEvidence(instance, database, contracts).RequireDelivery(snapshot, connection, transaction);
        return snapshot;
    }

    internal ImmutableArray<BlobReference> ReadReferences(NotificationDeliverySnapshot snapshot)
    {
        var document = snapshot.Document;
        var result = ImmutableArray.CreateBuilder<BlobReference>();
        if (document.Source.Kind == "executionReceipt")
        { result.Add(document.Source.TotalPlan); result.Add(document.Source.DefinitionBundle); }
        return result.Distinct().ToImmutableArray();
    }

    private void RequireExecutionSource(NotificationDeliverySnapshot snapshot,
        Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction,
        ReceiptReadContext? context)
    {
        if (context is not null)
        {
            new ReceiptRouteCodec(instance, database, contracts).RequireOrigin(snapshot, context, connection, transaction);
            return;
        }
        var document = snapshot.Document;
        var receipt = document.Source.Receipt;
        var registered = OperationRecoveryStore.ReadInside(connection, transaction, receipt.JournalId);
        if (registered.Kind != JournalKind.RunAttempt || registered.Phase != JournalPhase.Committed)
            throw new IOException("notification_delivery_source_unbound");
        var planReference = AttemptReference(registered);
        var owner = database.AttemptReads?.Find(registered.JournalId);
        var metadata = owner?.ReadPlanMetadata(registered, planReference);
        var attempt = metadata?.Plan ?? AttemptPlanCodec.ReadFrozen(ReadBytes(planReference));
        var source = document.Source;
        if (attempt.JournalId != receipt.JournalId.ToString("D") || attempt.OperationId != receipt.OperationId.ToString("D") ||
            attempt.RunId != receipt.Facts.RunId.ToString("D") || attempt.AttemptId != receipt.Facts.AttemptId.ToString("D") ||
            attempt.AttemptOrdinal != receipt.Facts.Ordinal || attempt.ExecutionPlan.RelativePath != source.TotalPlan.RelativePath ||
            attempt.ExecutionPlan.SizeBytes != source.TotalPlan.SizeBytes || attempt.ExecutionPlan.Sha256 != source.TotalPlan.Sha256)
            throw new IOException("notification_delivery_source_unbound");
        var total = metadata?.Total ?? ExecutionPlanCodec.ReadFrozen(ReadBytes(source.TotalPlan));
        if (total.RunId != attempt.RunId || total.InstanceId != instance.InstanceId.ToString("D") ||
            new BlobReference(total.DefinitionBundle.RelativePath, total.DefinitionBundle.SizeBytes, total.DefinitionBundle.Sha256) != source.DefinitionBundle)
            throw new IOException("notification_delivery_source_unbound");
        if (source.RouteKind == "queue" && total.QueueId != source.RouteId.ToString("D") ||
            source.RouteKind == "binding" && !total.Selection.Any(item => item.BindingId == source.RouteId.ToString("D")))
            throw new IOException("notification_delivery_route_unbound");
        _ = (metadata is null ? null : owner?.ReadDefinitions()) ??
            ExecutionPlanCodec.ReadDefinitions(ReadBytes(source.DefinitionBundle));
        if (document.Registration is not null)
            new ReceiptRouteCodec(instance, database, contracts).RequireOrigin(snapshot, connection, transaction);
    }

    private BlobReference AttemptReference(RegisteredJournal registered)
    {
        return RuntimePayloadStore.PlanReference(instance, registered.PlanPath, registered.PlanDigest);
    }

    private byte[] ReadBytes(BlobReference reference)
    {
        if (reference.SizeBytes is < 1 or > StrictJson.MaximumBytes) throw new IOException("notification_delivery_metadata_limit");
        using var input = new RuntimePayloadStore(instance, contracts).OpenVerified(reference);
        var bytes = new byte[checked((int)input.Length)]; input.ReadExactly(bytes); return bytes;
    }

    private static void RequireReferenceRows(Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction transaction, NotificationDeliveryDocument document)
    {
        using (var command = NotificationDeliveryRows.Command(connection, transaction,
            "SELECT field,revision,secret_id FROM main.notification_delivery_secrets WHERE operation_id=$0 ORDER BY field;",
            document.OperationId.ToString("D")))
        using (var rows = command.ExecuteReader())
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (rows.Read())
            {
                var field = document.Secrets.SingleOrDefault(item =>
                    NexusPipeline.Core.Secrets.NotificationSecretFields.Name(item.Field) == rows.GetString(0));
                if (field is null || !seen.Add(rows.GetString(0)) || field.Reference.Revision != rows.GetInt64(1) ||
                    field.Reference.SecretId?.ToString("D") != (rows.IsDBNull(2) ? null : rows.GetString(2)))
                    throw new IOException("notification_delivery_reference_unbound");
                NotificationDeliveryRows.RequirePayload(connection, transaction, field, allowRetired: true);
                NotificationCatalogRows.RequireFieldProvenance(connection, transaction, document.InstanceId, document.Task.TaskId,
                    NexusPipeline.Core.Secrets.NotificationSecretFields.Name(field.Field), field.Reference, document.CatalogRevision);
            }
            if (seen.Count != document.Secrets.Length) throw new IOException("notification_delivery_reference_unbound");
        }
        using var assets = NotificationDeliveryRows.Command(connection, transaction,
            "SELECT run_id,digest,kind,size_bytes FROM main.notification_delivery_assets WHERE operation_id=$0;",
            document.OperationId.ToString("D"));
        using var row = assets.ExecuteReader();
        if (document.Attachment is { } expected)
        {
            if (!row.Read() || row.GetString(0) != expected.RunId.ToString("D") || row.GetString(1) != expected.Sha256 ||
                row.GetInt32(2) != (int)expected.Kind || row.GetInt64(3) != expected.SizeBytes)
                throw new IOException("notification_delivery_attachment_unbound");
        }
        if (row.Read()) throw new IOException("notification_delivery_attachment_unbound");
    }
}

internal sealed class ExplicitSourceEvidence(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
{
    internal void RequireDelivery(NotificationDeliverySnapshot delivery, SqliteConnection connection, SqliteTransaction transaction)
    {
        if (delivery.Document.Source.Kind == "manualInvocation")
        {
            var manualCodec = new NotificationManualCodec(instance, contracts);
            var manual = manualCodec.Read(delivery.Document.Source.ExplicitSource ?? throw NotificationManualCodec.Invalid(), connection, transaction, default);
            var target = manual.Document.Targets.SingleOrDefault(item => item.TaskId == delivery.Document.Task.TaskId) ?? throw NotificationManualCodec.Invalid();
            if (!NotificationCatalogCodec.Encode(delivery.Document).AsSpan().SequenceEqual(NotificationCatalogCodec.Encode(manualCodec.Delivery(manual, target))))
                throw NotificationManualCodec.Invalid();
            NotificationManualRows.RequireMembership(connection, transaction, delivery); return;
        }
        if (delivery.Document.Source.Kind == "scheduledInvocation")
        {
            var scheduledCodec = new NotificationScheduledCodec(instance, contracts);
            var scheduled = scheduledCodec.Read(delivery.Document.Source.ExplicitSource ?? throw NotificationScheduledCodec.Invalid(), connection, transaction, default);
            var target = scheduled.Document.Targets.SingleOrDefault(item => item.TaskId == delivery.Document.Task.TaskId) ?? throw NotificationScheduledCodec.Invalid();
            var expectedScheduled = scheduledCodec.Delivery(scheduled, target);
            if (!NotificationCatalogCodec.Encode(delivery.Document).AsSpan().SequenceEqual(NotificationCatalogCodec.Encode(expectedScheduled)))
                throw NotificationScheduledCodec.Invalid();
            NotificationScheduledRows.RequireMembership(connection, transaction, delivery);
            return;
        }
        if (delivery.Document.Source.Kind != "savedTaskTest" || delivery.Document.Source.ExplicitSource is null)
            throw TaskTestCodec.Invalid();
        var codec = new TaskTestCodec(instance, database);
        var source = codec.Read(delivery.Document.Source.ExplicitSource, connection, transaction);
        var expected = codec.Delivery(source);
        if (!NotificationCatalogCodec.Encode(delivery.Document).AsSpan().SequenceEqual(NotificationCatalogCodec.Encode(expected)))
            throw TaskTestCodec.Invalid();
        TaskTestRows.RequireMembership(connection, transaction, delivery);
    }
}
