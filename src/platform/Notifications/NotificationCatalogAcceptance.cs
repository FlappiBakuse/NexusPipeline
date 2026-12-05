using System.Runtime.Versioning;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Notifications;

[SupportedOSPlatform("windows")]
internal sealed class NotificationCatalogAcceptance(RuntimeInstance instance, NexusStateDatabase database)
{
    internal bool Accept(PreparedNotificationPublication prepared, DateTimeOffset acceptedAt)
    {
        var publication = prepared.Publication;
        if (publication.Document.InstanceId != database.InstanceId || publication.Document.InstanceId != instance.InstanceId ||
            !prepared.Payloads.Keys.ToHashSet().SetEquals(publication.Document.Secrets
                .Where(change => change.Disposition == SecretDisposition.Set).Select(change => change.OperationId)))
            throw new IOException("notification_publication_instance_unbound");
        prepared.RequireReadablePayloads();
        var committed = database.Write((connection, transaction) =>
        {
            if (!NotificationCatalogRows.AcceptInside(connection, transaction, publication)) return false;
            foreach (var field in publication.Document.Secrets)
            {
                var key = SecretFieldKey.NotificationTask(instance.InstanceId, publication.Document.Request.TaskId!.Value, field.Field);
                var operation = SecretFieldStore.Identity(field.OperationId, key, field.Before.Revision, field.Disposition);
                if (!OperationRows.Accept(connection, transaction, operation, acceptedAt).IsNew)
                    throw new IOException("notification_child_operation_reused");
                var candidate = prepared.Payloads.TryGetValue(field.OperationId, out var staged) ?
                    SecretFieldStore.RegisterCandidate(connection, transaction, field.OperationId, field.After.SecretId, staged) : null;
                SecretFieldStore.WriteResult(connection, transaction, operation, key, field.After,
                    candidate, field.ResultReadable, field.ReplayProof);
            }
            foreach (var retirement in prepared.Retirements) retirement.RegisterInside(connection, transaction);
            var document = NotificationConfigDocument.PrepareInside(instance, connection, transaction, publication.Document.OperationId, publication.Before.Catalog,
                publication.After.Catalog, publication.Document.Request.TaskId, publication.Document.Secrets);
            NotificationCatalogRows.RecordCommit(connection, transaction, publication, NotificationConfigVersion.Describe(document));
            return true;
        }, durable: true);
        if (committed)
            foreach (var retirement in prepared.Retirements) retirement.Materialize(database);
        return committed;
    }
}
