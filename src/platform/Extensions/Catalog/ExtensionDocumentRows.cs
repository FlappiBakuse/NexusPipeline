using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Operations;
using NexusPipeline.Extensibility.State;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Extensions;

internal static class ExtensionDocumentRows
{
    internal const long MaximumRevision = 9007199254740991;

    internal static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    internal static ExtensionDocument? Read(SqliteConnection connection, SqliteTransaction? transaction,
        string extensionId, string name)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT revision,size_bytes,sha256,content FROM main.extension_documents WHERE extension_id=$extension AND name=$name;";
        command.Parameters.AddWithValue("$extension", extensionId); command.Parameters.AddWithValue("$name", name);
        using var row = command.ExecuteReader();
        if (!row.Read()) return null;
        var revision = row.GetInt64(0); var length = row.GetInt32(1); var digest = row.GetString(2);
        if (revision is < 1 or > MaximumRevision || length is < 1 or > 1048576)
            throw new IOException("extension_document_unrecognized");
        var bytes = (byte[])row.GetValue(3);
        using var parsed = StrictJson.Parse(bytes);
        return new(revision, digest, bytes);
    }

    internal static DocumentCommit? ReadCommit(SqliteConnection connection, SqliteTransaction? transaction,
        Guid operationId, string extensionId, string subject)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT o.subject_id,o.operation_kind,o.status,json_extract(d.receipt_json,'$.extensionId'),json_extract(d.receipt_json,'$.revision'),json_extract(d.receipt_json,'$.sha256') " +
            "FROM main.operations o LEFT JOIN main.operation_deduplication d ON d.operation_id=o.operation_id WHERE o.operation_id=$id;";
        command.Parameters.AddWithValue("$id", operationId.ToString("D"));
        using var row = command.ExecuteReader();
        if (!row.Read() || row.GetString(0) != subject) return null;
        if (row.GetString(1) != "extension.document.write" || row.GetString(2) != "completed" || row.IsDBNull(3) ||
            row.GetString(3) != extensionId) throw new OperationConflictException();
        return new(operationId, row.GetInt64(4), row.GetString(5), false);
    }

    internal static DocumentCommit Write(SqliteConnection connection, SqliteTransaction transaction,
        OperationIdentity identity, string extensionId, string name, long expectedRevision, byte[] bytes, string digest)
    {
        var accepted = OperationRows.Accept(connection, transaction, identity, DateTimeOffset.UtcNow);
        if (!accepted.IsNew) return ReadCommit(connection, transaction, identity.OperationId, extensionId, identity.SubjectId)
            ?? throw new IOException("extension_document_commit_missing");
        return WriteAccepted(connection, transaction, identity, extensionId, name, expectedRevision, bytes, digest);
    }

    internal static DocumentCommit WriteAccepted(SqliteConnection connection, SqliteTransaction transaction,
        OperationIdentity identity, string extensionId, string name, long expectedRevision, byte[] bytes, string digest)
    {
        if (OperationRows.ReadExisting(connection, transaction, identity)?.Status != "accepted")
            throw new IOException("extension_document_acceptance_missing");
        var before = Read(connection, transaction, extensionId, name);
        if ((before?.Revision ?? 0) != expectedRevision) throw new InvalidOperationException("extension_document_revision_conflict");
        if (expectedRevision == MaximumRevision) throw new InvalidOperationException("extension_document_revision_exhausted");
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        if (before is null)
        {
            command.CommandText = "SELECT COUNT(*) FROM main.extension_documents WHERE extension_id=$extension;";
            command.Parameters.AddWithValue("$extension", extensionId);
            if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) >= 64)
                throw new IOException("extension_document_count_limit");
            command.Parameters.Clear();
        }
        using var parsed = StrictJson.Parse(bytes);
        if (Digest(bytes) != digest) throw new IOException("extension_document_digest_unbound");
        var revision = expectedRevision + 1;
        command.CommandText = "INSERT INTO main.extension_documents(extension_id,name,revision,size_bytes,sha256,operation_id,content) " +
            "VALUES($extension,$name,$revision,$size,$sha,$operation,$content) ON CONFLICT(extension_id,name) DO UPDATE SET " +
            "revision=excluded.revision,size_bytes=excluded.size_bytes,sha256=excluded.sha256,operation_id=excluded.operation_id,content=excluded.content;";
        command.Parameters.AddWithValue("$extension", extensionId); command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$revision", revision); command.Parameters.AddWithValue("$size", bytes.Length);
        command.Parameters.AddWithValue("$sha", digest); command.Parameters.AddWithValue("$operation", identity.OperationId.ToString("D"));
        command.Parameters.AddWithValue("$content", bytes);
        command.ExecuteNonQuery();
        DatabaseConnections.Execute(connection, transaction, "INSERT INTO main.operation_deduplication VALUES($0,$1,$2,$3);",
            identity.SubjectId, identity.OperationId, identity.RequestDigest,
            JsonSerializer.Serialize(new { extensionId, name, revision, sha256 = digest }));
        command.CommandText = "UPDATE main.operations SET status='completed' WHERE operation_id=$operation;";
        command.ExecuteNonQuery();
        return new(identity.OperationId, revision, digest, true);
    }

    internal static OperationIdentity Identity(Guid operationId, string subject, string extensionId,
        string name, long expectedRevision, string digest) => new(operationId, subject,
            Digest(JsonSerializer.SerializeToUtf8Bytes(new { extensionId, name, expectedRevision, sha256 = digest })), "extension.document.write");
}

internal static class ExtensionDataNames
{
    internal static void Require(string name)
    {
        if (name is not { Length: >= 1 and <= 80 } || name.Any(character =>
            character is not (>= 'a' and <= 'z') and not (>= '0' and <= '9') and not '-' and not '.' and not '_'))
            throw new ArgumentException("extension_document_name_invalid");
    }
}
