using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Security;

[SupportedOSPlatform("windows")]
internal sealed class SecretDocumentInventory(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
{
    internal void VisitReferences(Action<BlobReference> include)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        var sources = new List<BlobReference>();
        using (var command = SecretDocumentRows.Command(connection, null, "SELECT relative_path,size_bytes,sha256 FROM main.secret_document_publications;"))
        using (var rows = command.ExecuteReader())
            while (rows.Read()) sources.Add(new(rows.GetString(0), rows.GetInt64(1), rows.GetString(2)));
        foreach (var reference in sources)
        {
            var source = new SecretDocumentFormat(instance, contracts).Read(reference);
            _ = new SecretDocumentPublisher(instance, database, contracts).Status(source);
            include(source.Document.Content);
            if (source.Document.ProjectChoice is { } project) include(project.Manifest);
        }
    }

    internal void Verify()
    {
        var references = new List<(Guid OperationId, BlobReference Reference)>();
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
        using (var command = SecretDocumentRows.Command(connection, null,
            "SELECT operation_id,relative_path,size_bytes,sha256 FROM main.secret_document_publications;"))
        using (var rows = command.ExecuteReader())
            while (rows.Read()) references.Add((Guid.ParseExact(rows.GetString(0), "D"), new(rows.GetString(1), rows.GetInt64(2), rows.GetString(3))));
        foreach (var item in references)
        {
            var source = new SecretDocumentFormat(instance, contracts).Read(item.Reference);
            if (source.Document.OperationId != item.OperationId) throw SecretDocumentFormat.Invalid();
            if (new SecretDocumentPublisher(instance, database, contracts).Status(source) != "completed")
                throw SecretDocumentFormat.Invalid();
            VerifyFields(source);
        }
    }

    private void VerifyFields(BoundSecretDocument source)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        using (var command = SecretDocumentRows.Command(connection, transaction,
            "SELECT child_operation_id,subject_id,field FROM main.secret_document_fields WHERE parent_operation_id=$0;", source.Document.OperationId.ToString("D")))
        using (var rows = command.ExecuteReader())
        {
            var fields = new HashSet<(Guid, Guid, string)>();
            while (rows.Read()) fields.Add((Guid.ParseExact(rows.GetString(0), "D"), Guid.ParseExact(rows.GetString(1), "D"), rows.GetString(2)));
            if (fields.Count != source.Document.Secrets.Length || source.Document.Secrets.Any(change => !fields.Contains((change.OperationId, change.SubjectId, change.Field))))
                throw SecretDocumentFormat.Invalid();
        }
        foreach (var change in source.Document.Secrets)
        {
            var identity = SecretFieldStore.Identity(change.OperationId, new(source.Document.ExtensionId, change.SubjectId, change.Field), change.Before.Revision, change.Disposition);
            if (OperationRows.ReadExisting(connection, transaction, identity)?.Status != "completed") throw SecretDocumentFormat.Invalid();
        }
        transaction.Commit();
    }
}
