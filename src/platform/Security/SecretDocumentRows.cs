using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Extensibility.State;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Security;

internal sealed record SecretDocumentMutation(Guid SubjectId, string Field, Guid OperationId, SecretDisposition Disposition,
    SecretFieldReference Before, SecretFieldReference After, bool ResultReadable, string? ReplayProof);

internal sealed record SecretDocumentReceipt(Guid InstanceId, Guid OperationId, string SubjectId, string ExtensionId,
    string Name, long ExpectedRevision, BlobReference Content, ImmutableArray<SecretDocumentMutation> Secrets,
    ProjectChoicePublication? ProjectChoice, string RequestDigest)
{
    internal OperationIdentity Identity => new(OperationId, SubjectId, RequestDigest, "extension.document.write");
}

internal static class SecretDocumentRows
{
    internal static SecretDocumentReceipt? Find(SqliteConnection connection, SqliteTransaction? transaction, Guid operation)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT receipt_json FROM main.secret_document_publications WHERE operation_id=$0;", operation.ToString("D"));
        return command.ExecuteScalar() is string json ? Decode(json, operation) : null;
    }

    internal static void Insert(SqliteConnection connection, SqliteTransaction transaction, SecretDocumentReceipt receipt) =>
        DatabaseConnections.Execute(connection, transaction, "INSERT INTO main.secret_document_publications VALUES($0,$1);",
            receipt.OperationId, JsonSerializer.Serialize(receipt, RuntimeDocumentFile.Json));

    internal static DocumentCommit ReadCommit(SqliteConnection connection, SqliteTransaction? transaction, SecretDocumentReceipt receipt)
    {
        if (OperationRows.ReadExisting(connection, transaction, receipt.Identity)?.Status != "completed")
            throw Invalid();
        var commit = ExtensionDocumentRows.ReadCommit(connection, transaction, receipt.OperationId, receipt.ExtensionId, receipt.SubjectId);
        if (commit is null || commit.Revision != receipt.ExpectedRevision + 1 || commit.Sha256 != receipt.Content.Sha256)
            throw Invalid();
        return commit;
    }

    internal static SecretDocumentReceipt Decode(string json, Guid operation)
    {
        var receipt = JsonSerializer.Deserialize<SecretDocumentReceipt>(json, RuntimeDocumentFile.Json);
        if (receipt is null || receipt.OperationId != operation || receipt.Content is null || receipt.Secrets.IsDefault ||
            receipt.RequestDigest != Digest(receipt))
            throw Invalid();
        return receipt;
    }

    internal static string Digest(SecretDocumentReceipt receipt) => ExtensionDocumentRows.Digest(JsonSerializer.SerializeToUtf8Bytes(new
    {
        receipt.InstanceId, receipt.SubjectId, receipt.ExtensionId, receipt.Name, receipt.ExpectedRevision, receipt.Content,
        Secrets = receipt.Secrets.Select(change => new { change.SubjectId, change.Field, Revision = change.Before.Revision,
            change.Disposition, change.ReplayProof }),
        receipt.ProjectChoice
    }, RuntimeDocumentFile.Json));

    internal static Guid Child(Guid parent, Guid subject, string field) =>
        new(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { kind = "secret.document.child", parent, subject, field })).AsSpan(0, 16));

    internal static IOException Invalid() => new("secret_document_receipt_unrecognized");
}
