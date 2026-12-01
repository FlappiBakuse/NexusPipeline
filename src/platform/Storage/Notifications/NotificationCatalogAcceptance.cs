using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Storage.Secrets;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage.Notifications;

[SupportedOSPlatform("windows")]
internal sealed class NotificationCatalogAcceptance(RuntimeInstance instance, StateDatabase database)
{
    internal bool Accept(PreparedNotificationPublication prepared, DateTimeOffset acceptedAt, PreparedPublicationCommit? completion = null,
        Action<SqliteConnection, SqliteTransaction>? verifyHistory = null,
        Action<SqliteConnection, SqliteTransaction>? verifyCompletion = null)
    {
        var publication = prepared.Publication;
        if (publication.Document.InstanceId != database.InstanceId)
            throw new IOException("notification_publication_instance_unbound");
        prepared.RequireReadablePayloads();
        var payloads = prepared.Payloads.Select(payload =>
        {
            var plan = payload.Plan.ReadWire();
            var field = publication.Document.Secrets.Single(item => item.OperationId.ToString("D") == plan.OperationId);
            if (field.Preparation != payload.Reference || field.JournalId?.ToString("D") != plan.JournalId)
                throw new IOException("notification_publication_child_unbound");
            var key = SecretPreparationRows.Key(plan);
            var operation = SecretFieldStore.Identity(field.OperationId, key, field.Before.Revision, SecretDisposition.Set);
            _ = new SecretPreparationAcceptance(database).RequirePrepared(operation, payload);
            if (plan.NotificationPublication is not { } binding || binding.ParentOperationId != publication.Document.OperationId.ToString("D") ||
                binding.ParentRequestDigest != publication.Document.RequestDigest ||
                key.SubjectId != publication.Document.Request.TaskId || key.OwnerInstanceId != instance.InstanceId)
                throw new IOException("notification_publication_child_parent_unbound");
            return (Payload: payload, Plan: plan, Operation: operation);
        }).ToArray();
        if (payloads.Length != publication.Document.Secrets.Count(item => item.Disposition == SecretDisposition.Set))
            throw new IOException("notification_publication_child_coverage_invalid");
        if (completion is not null && completion.Publication != publication) throw new IOException("notification_completion_unbound");
        var writer = JournalWriterStore.CurrentWriter;
        return database.Write((connection, transaction) =>
        {
            verifyHistory?.Invoke(connection, transaction);
            if (!NotificationCatalogRows.AcceptInside(connection, transaction, publication, acceptedAt)) return false;
            prepared.Plans.Register(connection, transaction);
            foreach (var field in publication.Document.Secrets)
            {
                var key = SecretFieldKey.NotificationTask(instance.InstanceId, publication.Document.Request.TaskId!.Value, field.Field);
                var operation = SecretFieldStore.Identity(field.OperationId, key, field.Before.Revision, field.Disposition);
                if (field.Disposition == SecretDisposition.Set)
                {
                    var child = payloads.Single(item => item.Operation.OperationId == field.OperationId);
                    if (!SecretPreparationAcceptance.AcceptInside(connection, transaction, operation, child.Plan, child.Payload.Reference, writer))
                        throw new IOException("notification_child_operation_reused");
                }
                else if (!OperationRows.Accept(connection, transaction, operation, acceptedAt).IsNew)
                    throw new IOException("notification_child_operation_reused");
            }
            if (completion is not null)
            {
                NotificationBatchPublication.PublishInside(instance, database, connection, transaction, completion);
                verifyCompletion?.Invoke(connection, transaction);
            }
            return true;
        });
    }
}
