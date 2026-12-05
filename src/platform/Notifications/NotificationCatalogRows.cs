using Microsoft.Data.Sqlite;
using System.Text.Json;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Notifications;

internal static class NotificationCatalogRows
{
    internal sealed record CatalogReceipt(string Subject, string Digest, BlobReference Reference);

    internal static NotificationCatalogCursor? ReadCurrent(SqliteConnection connection, SqliteTransaction? transaction)
    {
        var catalog = NotificationConfigDocument.Read(connection, transaction).Catalog();
        if (catalog.Revision == 0) return null;
        using var identity = DatabaseConnections.Command(connection, transaction, "SELECT instance_id FROM state_identity WHERE singleton=1;");
        var instanceId = Guid.Parse(identity.ExecuteScalar() as string ?? throw new IOException("notification_instance_unbound"));
        var snapshot = NotificationCatalogCodec.Describe(instanceId, catalog);
        return new(catalog.Revision, snapshot.Reference);
    }

    internal static CatalogReceipt? ReadReceipt(SqliteConnection connection, SqliteTransaction? transaction, Guid operationId)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT subject,request_digest,json_extract(receipt_json,'$.publication')
            FROM main.operation_deduplication WHERE operation_id=$0;
            """, operationId.ToString("D"));
        using var row = command.ExecuteReader();
        if (!row.Read()) return null;
        if (row.IsDBNull(2)) throw new OperationConflictException();
        var reference = JsonSerializer.Deserialize<BlobReference>(row.GetString(2), RuntimeDocumentFile.Json)
            ?? throw new IOException("notification_publication_unbound");
        NotificationCatalogCodec.RequirePlan(reference);
        return new(row.GetString(0), row.GetString(1), reference);
    }

    internal static bool AcceptInside(SqliteConnection connection, SqliteTransaction transaction,
        NotificationPublicationSnapshot publication)
    {
        var document = publication.Document;
        if (ReadReceipt(connection, transaction, document.OperationId) is { } existing)
        {
            if (existing.Subject != document.SubjectId || existing.Digest != document.RequestDigest)
                throw new OperationConflictException();
            return false;
        }
        if (OperationRows.ReadExisting(connection, transaction, NotificationPublicationCodec.Identity(document)) is not null)
            throw new OperationConflictException();
        var config = NotificationConfigDocument.Read(connection, transaction);
        config.RequireCatalog(publication.Before.Catalog);
        foreach (var change in document.Secrets)
        {
            var taskId = document.Request.TaskId!.Value;
            config.RequireSecret(taskId, change.Field, change.Before.SecretId);
            SecretFieldRows.RequireReference(connection, transaction, SecretFieldKey.NotificationTask(document.InstanceId, taskId, change.Field), change.Before);
        }
        if (document.Request.Change == NotificationCatalogChange.Save && document.Request.ExpectedTaskRevision == 0)
        {
            using var insert = DatabaseConnections.Command(connection, transaction, """
                INSERT INTO main.notification_task_ids VALUES($0) ON CONFLICT DO NOTHING;
                """, document.Request.TaskId!.Value.ToString("D"));
            if (insert.ExecuteNonQuery() != 1) throw new IOException("notification_task_id_retired");
        }
        return true;
    }

    internal static void RecordCommit(SqliteConnection connection, SqliteTransaction transaction, NotificationPublicationSnapshot publication,
        NotificationConfigVersion configVersion)
    {
        var document = publication.Document;
        using var receipt = DatabaseConnections.Command(connection, transaction, """
            INSERT INTO main.operation_deduplication(subject,operation_id,request_digest,receipt_json) VALUES($0,$1,$2,$3);
            """, document.SubjectId, document.OperationId.ToString("D"), document.RequestDigest,
            JsonSerializer.Serialize(new { publication = publication.Reference, configVersion }, RuntimeDocumentFile.Json));
        receipt.ExecuteNonQuery();
    }

    internal static void RequireFieldProvenance(SqliteConnection connection, SqliteTransaction? transaction,
        Guid instanceId, Guid taskId, string field, SecretFieldReference actual, long maximumCatalogRevision)
    {
        if (maximumCatalogRevision is < 1 or > 9007199254740991) throw new IOException("notification_catalog_revision_invalid");
        if (actual.Revision == 0 && actual.SecretId is null) return;
        var key = SecretFieldKey.NotificationTask(instanceId, taskId, NotificationSecretFields.Parse(field));
        SecretFieldRows.RequireDatabaseKey(connection, transaction, key);
        using var query = DatabaseConnections.Command(connection, transaction, """
            SELECT 1 FROM main.operation_deduplication WHERE subject=$0
            AND json_extract(receipt_json,'$.revision')=$1 AND json_extract(receipt_json,'$.secretId') IS $2 LIMIT 1;
            """, $"notificationTask/{instanceId:D}/{taskId:D}/{field}", actual.Revision,
            actual.SecretId is { } id ? id.ToString("D") : DBNull.Value);
        if (query.ExecuteScalar() is null) throw new IOException("notification_secret_publication_unverified");
    }
}
