using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

internal sealed class ExtensionAssetFiles(string runtimeRoot)
{
    private static readonly object Gate = new();
    private static readonly ConditionalWeakTable<SqliteTransaction, List<Publication>> Pending = new();
    private readonly string _plugins = Path.Combine(runtimeRoot, "data", "plugins");

    private sealed record Publication(Guid OperationId, string Relative, string? Previous, string? Digest, long Size);

    internal static string Document(string extensionId, string name)
    {
        ExtensionIdentifiers.Require(extensionId);
        ExtensionDataNames.Require(name);
        return extensionId + "/" + RuntimeFileNames.EncodeResourceId(name) + ".json";
    }

    internal static string Image(string extensionId, string id, string type)
    {
        ExtensionIdentifiers.Require(extensionId);
        ExtensionImageBytes.RequireId(id);
        var extension = type switch
        {
            "image/png" => ".png", "image/jpeg" => ".jpg", "image/webp" => ".webp",
            _ => throw new IOException("extension_image_type_invalid")
        };
        return extensionId + "/images/" + id + extension;
    }

    internal void StageImageLinks(SqliteConnection connection, SqliteTransaction transaction, Guid operationId, string extensionId,
        string documentName, IReadOnlyList<string> images)
    {
        var document = Document(extensionId, documentName);
        var relative = extensionId + "/image-links/" + Path.GetFileName(document);
        var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(images.Order(StringComparer.Ordinal));
        lock (Gate)
        {
            Apply(connection, transaction, ReadPending(connection, transaction, relative));
            Stage(connection, transaction, operationId, relative, DigestAt(Resolve(relative)),
                ExtensionDocumentRows.Digest(bytes), bytes);
        }
    }

    internal byte[] Read(string relative, Guid operationId, string digest, int size)
    {
        lock (Gate)
        {
            var path = Resolve(relative);
            var stage = StagePath(path, operationId);
            return ReadVerified(File.Exists(stage) ? stage : path, digest, size);
        }
    }

    internal void Stage(SqliteConnection connection, SqliteTransaction transaction, Guid operationId, string relative,
        string? previous, string? digest, ReadOnlyMemory<byte> bytes)
    {
        lock (Gate)
        {
            // Finish an earlier committed publication for this path before accepting another revision.
            Apply(connection, transaction, ReadPending(connection, transaction, relative));
            var path = Resolve(relative);
            if (DigestAt(path) != previous) throw Changed();
            if (digest is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                using var parent = StableDirectoryLease.Acquire(Path.GetDirectoryName(path)!);
                var stage = StagePath(path, operationId);
                if (File.Exists(stage)) _ = ReadVerified(stage, digest, bytes.Length);
                else
                {
                    using var output = new FileStream(stage, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    try
                    {
                        output.Write(bytes.Span);
                        output.Flush();
                    }
                    catch
                    {
                        output.Dispose();
                        File.Delete(stage);
                        throw;
                    }
                }
            }
            var item = new Publication(operationId, relative, previous, digest, bytes.Length);
            Pending.GetOrCreateValue(transaction).Add(item);
            DatabaseConnections.Execute(connection, transaction,
                "INSERT INTO extension_file_publications VALUES($0,$1,$2,$3,$4);",
                operationId, relative, previous, digest, bytes.Length);
        }
    }

    internal void PublishCommitted(SqliteConnection connection, SqliteTransaction committed)
    {
        if (!Pending.TryGetValue(committed, out var pending)) return;
        lock (Gate)
        {
            using var transaction = connection.BeginTransaction();
            Apply(connection, transaction, pending);
            transaction.Commit();
        }
    }

    internal void DiscardUncommitted(SqliteTransaction transaction)
    {
        if (!Pending.TryGetValue(transaction, out var pending)) return;
        lock (Gate)
            foreach (var item in pending.Where(item => item.Digest is not null))
                File.Delete(StagePath(Resolve(item.Relative), item.OperationId));
    }

    internal void Recover(SqliteConnection connection)
    {
        lock (Gate)
        {
            using var transaction = connection.BeginTransaction();
            Apply(connection, transaction, ReadPending(connection, transaction, null));
            transaction.Commit();
        }
    }

    private void Apply(SqliteConnection connection, SqliteTransaction transaction, IReadOnlyList<Publication> publications)
    {
        foreach (var item in publications.OrderBy(PublicationOrder))
        {
            var path = Resolve(item.Relative);
            var current = DigestAt(path);
            if (current != item.Digest)
            {
                if (current != item.Previous) throw Changed();
                using var parent = StableDirectoryLease.Acquire(Path.GetDirectoryName(path)!);
                if (item.Digest is null) File.Delete(path);
                else
                {
                    var stage = StagePath(path, item.OperationId);
                    _ = ReadVerified(stage, item.Digest, checked((int)item.Size));
                    File.Move(stage, path, overwrite: current is not null);
                }
            }
            else if (item.Digest is not null) File.Delete(StagePath(path, item.OperationId));
            DatabaseConnections.Execute(connection, transaction,
                "DELETE FROM extension_file_publications WHERE relative_path=$0 AND operation_id=$1;", item.Relative, item.OperationId);
        }
    }

    private static int PublicationOrder(Publication item)
    {
        var directory = item.Relative.Split('/')[1];
        if (directory == "images") return item.Digest is null ? 3 : 0;
        return directory == "image-links" ? 2 : 1;
    }

    private static List<Publication> ReadPending(SqliteConnection connection, SqliteTransaction transaction, string? relative)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT operation_id,relative_path,previous_sha256,sha256,size_bytes
            FROM extension_file_publications WHERE $0 IS NULL OR relative_path=$0;
            """, (object?)relative ?? DBNull.Value);
        using var reader = command.ExecuteReader();
        var results = new List<Publication>();
        while (reader.Read()) results.Add(new(Guid.ParseExact(reader.GetString(0), "D"), reader.GetString(1),
            reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetString(3), reader.GetInt64(4)));
        return results;
    }

    private string Resolve(string relative)
    {
        var components = relative.Split('/');
        if (components.Length is < 2 or > 3 || components.Any(component => !RuntimeFileNames.IsLeaf(component)) ||
            components.Length == 2 && !components[1].EndsWith(".json", StringComparison.Ordinal) ||
            components.Length == 3 && (components[1] switch
            {
                "images" => Path.GetExtension(components[2]) is not (".png" or ".jpg" or ".webp"),
                "image-links" => !components[2].EndsWith(".json", StringComparison.Ordinal),
                _ => true
            })) throw Changed();
        ExtensionIdentifiers.Require(components[0]);
        return PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(_plugins, relative));
    }

    private static string StagePath(string path, Guid operationId) =>
        PhysicalPathPolicy.NormalizeWithoutLinks(path + "." + operationId.ToString("N") + ".tmp");

    private static byte[] ReadVerified(string path, string digest, int size)
    {
        if (size is < 1 or > 8388608) throw Changed();
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length != size) throw Changed();
        var bytes = new byte[size];
        input.ReadExactly(bytes);
        return ExtensionDocumentRows.Digest(bytes) == digest ? bytes : throw Changed();
    }

    private static string? DigestAt(string path)
    {
        if (!File.Exists(path)) return null;
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (input.Length is < 1 or > 8388608) throw Changed();
        return Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(input));
    }

    private static IOException Changed() => new("extension_asset_publication_changed");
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
