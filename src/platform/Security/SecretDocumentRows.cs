using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Extensibility.State;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Security;

[SupportedOSPlatform("windows")]
internal static class SecretDocumentRows
{
    internal static DocumentCommit ReadCommit(SqliteConnection connection, SqliteTransaction transaction, SecretDocumentPublication document)
    {
        using var command = Command(connection, transaction, """
            SELECT request_digest,receipt_json FROM main.operation_deduplication WHERE subject=$0 AND operation_id=$1;
            """, document.SubjectId, document.OperationId.ToString("D"));
        using var row = command.ExecuteReader();
        if (!row.Read() || row.GetString(0) != document.RequestDigest || row.IsDBNull(1)) throw SecretDocumentFormat.Invalid();
        var commit = JsonSerializer.Deserialize<DocumentCommit>(row.GetString(1), RuntimeDocumentFile.Json);
        if (commit is null || commit.OperationId != document.OperationId || commit.IsNew) throw SecretDocumentFormat.Invalid();
        return commit;
    }

    internal static void RecordCommit(SqliteConnection connection, SqliteTransaction transaction, SecretDocumentPublication document, DocumentCommit commit)
        => Execute(connection, transaction, """
            INSERT INTO main.operation_deduplication(subject,operation_id,request_digest,receipt_json) VALUES($0,$1,$2,$3);
            """, document.SubjectId, document.OperationId.ToString("D"), document.RequestDigest,
            JsonSerializer.Serialize(commit with { IsNew = false }, RuntimeDocumentFile.Json));

    internal static BlobReference? Find(SqliteConnection connection, SqliteTransaction? transaction, Guid operation)
    {
        using var command = Command(connection, transaction,
            "SELECT relative_path,size_bytes,sha256 FROM main.secret_document_publications WHERE operation_id=$0;", operation.ToString("D"));
        using var row = command.ExecuteReader();
        return row.Read() ? new(row.GetString(0), row.GetInt64(1), row.GetString(2)) : null;
    }

    internal static string Status(SqliteConnection connection, SqliteTransaction transaction, BoundSecretDocument source)
    {
        var document = source.Document;
        var existing = OperationRows.ReadExisting(connection, transaction, SecretDocumentFormat.Identity(document));
        if (existing is null || existing.Status is not ("accepted" or "completed") || Find(connection, transaction, document.OperationId) != source.Reference)
            throw SecretDocumentFormat.Invalid();
        using var command = Command(connection, transaction,
            "SELECT extension_id,document_name FROM main.secret_document_publications WHERE operation_id=$0;", document.OperationId.ToString("D"));
        using var row = command.ExecuteReader();
        if (!row.Read() || row.GetString(0) != document.ExtensionId || row.GetString(1) != document.Name) throw SecretDocumentFormat.Invalid();
        return existing.Status;
    }

    internal static bool Accept(SqliteConnection connection, SqliteTransaction transaction, BoundSecretDocument source,
        Extensions.ExtensionAssetFiles files)
    {
        var document = source.Document;
        var identity = SecretDocumentFormat.Identity(document);
        var existing = OperationRows.ReadExisting(connection, transaction, identity);
        if (existing is not null) { _ = Status(connection, transaction, source); return false; }
        using (var pending = Command(connection, transaction, "SELECT 1 FROM main.secret_document_publications p " +
            "JOIN main.operations o ON o.operation_id=p.operation_id WHERE p.extension_id=$0 AND p.document_name=$1 AND o.status='accepted' LIMIT 1;",
            document.ExtensionId, document.Name))
            if (pending.ExecuteScalar() is not null) throw new IOException("secret_document_publication_pending");
        Before(connection, transaction, source, files);
        if (!OperationRows.Accept(connection, transaction, identity, DateTimeOffset.UtcNow).IsNew) throw SecretDocumentFormat.Invalid();
        Execute(connection, transaction, "INSERT INTO main.secret_document_publications VALUES($0,$1,$2,$3,$4,$5);",
            document.OperationId.ToString("D"), document.ExtensionId, document.Name, source.Reference.RelativePath, source.Reference.SizeBytes, source.Reference.Sha256);
        foreach (var change in document.Secrets)
            Execute(connection, transaction, "INSERT INTO main.secret_document_fields VALUES($0,$1,$2,$3);",
                document.OperationId.ToString("D"), change.OperationId.ToString("D"), change.SubjectId.ToString("D"), change.Field);
        return true;
    }

    internal static void Pending(SqliteConnection connection, SqliteTransaction transaction, BoundSecretDocument source,
        Extensions.ExtensionAssetFiles files)
    {
        if (Status(connection, transaction, source) != "accepted") throw new IOException("secret_document_publication_not_pending");
        Before(connection, transaction, source, files);
    }

    internal static void Before(SqliteConnection connection, SqliteTransaction transaction, BoundSecretDocument source,
        Extensions.ExtensionAssetFiles files)
    {
        var document = source.Document;
        if ((ExtensionDocumentRows.Read(connection, transaction, document.ExtensionId, document.Name, files)?.Revision ?? 0) != document.ExpectedRevision)
            throw new InvalidOperationException("extension_document_revision_conflict");
        foreach (var change in document.Secrets)
            SecretFieldRows.RequireReference(connection, transaction, new(document.ExtensionId, change.SubjectId, change.Field), change.Before);
    }

    internal static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql, params object[] values)
    {
        var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        for (var index = 0; index < values.Length; index++) command.Parameters.AddWithValue("$" + index, values[index]);
        return command;
    }
    internal static void Execute(SqliteConnection connection, SqliteTransaction transaction, string sql, params object[] values)
    { using var command = Command(connection, transaction, sql, values); command.ExecuteNonQuery(); }
}
