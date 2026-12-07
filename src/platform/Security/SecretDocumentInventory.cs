using System.Runtime.Versioning;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Security;

[SupportedOSPlatform("windows")]
internal sealed class SecretDocumentInventory(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
{
    internal void Verify()
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        using var query = DatabaseConnections.Command(connection, transaction,
            "SELECT operation_id,receipt_json FROM main.secret_document_publications;");
        using var rows = query.ExecuteReader();
        var blobs = new RuntimePayloadStore(instance, contracts);
        while (rows.Read())
        {
            var receipt = SecretDocumentRows.Decode(rows.GetString(1), Guid.ParseExact(rows.GetString(0), "D"));
            if (receipt.InstanceId != instance.InstanceId) throw SecretDocumentRows.Invalid();
            _ = SecretDocumentRows.ReadCommit(connection, transaction, receipt);
            blobs.Verify(receipt.Content);
            foreach (var change in receipt.Secrets)
            {
                var key = new Core.Secrets.SecretFieldKey(receipt.ExtensionId, change.SubjectId, change.Field);
                var operation = SecretFieldStore.Identity(change.OperationId, key, change.Before.Revision, change.Disposition);
                var saved = SecretFieldStore.ReadReplay(connection, transaction, operation, change.ReplayProof);
                if (saved is null || saved.Revision != change.After.Revision || saved.SecretId != change.After.SecretId)
                    throw SecretDocumentRows.Invalid();
            }
            if (receipt.ProjectChoice is { } project)
                ProjectChoicePublisher.RequireCompleted(instance, database, contracts, connection, transaction,
                    receipt.OperationId, receipt.SubjectId, project);
        }
    }
}
