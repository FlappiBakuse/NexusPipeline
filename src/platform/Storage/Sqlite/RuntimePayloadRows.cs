using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;

namespace NexusPipeline.Platform.Storage.Sqlite;

internal sealed class RuntimePayloadRows(RuntimeInstance instance)
{
    private readonly string _path = DatabaseLayout.RuntimePath(instance);

    internal BlobReference Save(ReadOnlyMemory<byte> value, bool json)
    {
        if (value.Length > StrictJson.MaximumBytes) throw new IOException("runtime_payload_size_limit");
        var bytes = value.ToArray();
        if (json)
        {
            using var document = StrictJson.Parse(bytes);
        }
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var reference = json ? BlobReference.Plan(digest, bytes.Length) : BlobReference.Content(digest, bytes.Length);
        if (DatabaseTransactionContext.Find(_path) is { } ambient)
            Insert(ambient.Connection, ambient.Transaction, reference, bytes);
        else
        {
            using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: false);
            using var transaction = connection.BeginTransaction(deferred: false);
            Insert(connection, transaction, reference, bytes);
            transaction.Commit();
        }
        return reference;
    }

    private static void Insert(SqliteConnection connection, SqliteTransaction transaction, BlobReference reference, byte[] bytes)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "INSERT INTO runtime_payloads(reference,digest,bytes) VALUES($0,$1,$2) ON CONFLICT(reference) DO NOTHING;",
            reference.RelativePath, reference.Sha256, bytes);
        if (command.ExecuteNonQuery() == 1) return;
        command.CommandText = "SELECT 1 FROM runtime_payloads WHERE reference=$0 AND digest=$1 AND bytes=$2;";
        if (command.ExecuteScalar() is null) throw new IOException("runtime_payload_digest_mismatch");
    }

    internal byte[]? Find(BlobReference reference)
    {
        var bytes = Read(reference.RelativePath, reference.Sha256, "bytes") as byte[];
        if (bytes is not null && (bytes.LongLength != reference.SizeBytes ||
            Convert.ToHexStringLower(SHA256.HashData(bytes)) != reference.Sha256))
            throw new IOException("runtime_payload_digest_mismatch");
        return bytes;
    }

    internal BlobReference PlanReference(string path, string digest)
    {
        var reference = BlobReference.Plan(digest, 0);
        if (path != reference.RelativePath || !reference.HasValidDigest())
            throw new IOException("runtime_plan_reference_invalid");
        var length = Read(path, digest, "length(bytes)") is long size ? size : throw new FileNotFoundException("runtime_plan_missing");
        return reference with { SizeBytes = length };
    }

    private object? Read(string path, string digest, string column)
    {
        var databasePath = HistoryReadScope.ReadPath(instance);
        if (DatabaseTransactionContext.Find(databasePath) is { } ambient)
            return ReadInside(ambient.Connection, ambient.Transaction);
        using var connection = DatabaseConnections.Open(databasePath, readOnly: true, allowPooling: true);
        DatabaseInspector.VerifyIdentity(connection, instance.InstanceId, null);
        return ReadInside(connection, null);

        object? ReadInside(SqliteConnection connection, SqliteTransaction? transaction)
        {
            using var command = DatabaseConnections.Command(connection, transaction,
                $"SELECT {column} FROM runtime_payloads WHERE reference=$0 AND digest=$1;", path, digest);
            return command.ExecuteScalar();
        }
    }
}
