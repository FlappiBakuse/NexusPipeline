using System.Text.Json;
using NexusPipeline.Platform.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Operations;
using NexusPipeline.Extensibility.State;

namespace NexusPipeline.Platform.Extensions;

internal static class ExtensionImageRows
{
    internal static IReadOnlyList<ExtensionImageInfo> List(SqliteConnection connection, SqliteTransaction? transaction,
        string extensionId, string documentName)
    {
        using var command = Command(connection, transaction, extensionId);
        command.CommandText = "SELECT i.image_id,i.content_type,i.size_bytes,i.width,i.height FROM main.extension_images i " +
            "JOIN main.extension_documents d ON d.extension_id=i.extension_id JOIN json_each(d.images_json) r ON r.value=i.image_id " +
            "WHERE d.extension_id=$extension AND d.name=$name ORDER BY i.image_id;";
        command.Parameters.AddWithValue("$name", documentName);
        using var rows = command.ExecuteReader(); var result = new List<ExtensionImageInfo>();
        while (rows.Read())
        {
            if (result.Count == 32) throw new IOException("extension_image_inventory_limit");
            var info = new ExtensionImageInfo(rows.GetString(0), rows.GetString(1), rows.GetInt64(2), rows.GetInt32(3), rows.GetInt32(4));
            RequireMetadata(info); result.Add(info);
        }
        return result;
    }

    internal static ExtensionImageContent Read(SqliteConnection connection, SqliteTransaction? transaction,
        string extensionId, string imageId)
    {
        using var command = Command(connection, transaction, extensionId);
        command.CommandText = "SELECT content_type,size_bytes,width,height,content FROM main.extension_images i " +
            "WHERE extension_id=$extension AND image_id=$image AND EXISTS(SELECT 1 FROM main.extension_documents d,json_each(d.images_json) r " +
            "WHERE d.extension_id=i.extension_id AND r.value=i.image_id);";
        command.Parameters.AddWithValue("$image", imageId);
        using var row = command.ExecuteReader();
        if (!row.Read()) throw new IOException("extension_image_unavailable");
        var type = row.GetString(0);
        var bytes = (byte[])row.GetValue(4);
        var info = ExtensionImageBytes.Inspect(type, bytes);
        if (info.Id != imageId || info.Width != row.GetInt32(2) || info.Height != row.GetInt32(3))
            throw new IOException("extension_image_unrecognized");
        return new(info, bytes);
    }

    internal static DocumentCommit Write(SqliteConnection connection, SqliteTransaction transaction,
        OperationIdentity identity, string extensionId, string name, long expectedRevision, byte[] json,
        IReadOnlyList<string> images, ExtensionImageContent? addition)
    {
        var commit = ExtensionDocumentRows.Write(connection, transaction, identity, extensionId, name,
            expectedRevision, json, ExtensionDocumentRows.Digest(json));
        if (!commit.IsNew) return commit;
        if (addition is not null) Insert(connection, transaction, identity.OperationId, extensionId, addition);
        foreach (var id in images)
        {
            using var found = DatabaseConnections.Command(connection, transaction,
                "SELECT 1 FROM main.extension_images WHERE extension_id=$0 AND image_id=$1;", extensionId, id);
            if (found.ExecuteScalar() is null) throw new IOException("extension_image_unavailable");
        }
        SetLinks(connection, transaction, extensionId, name, images);
        DatabaseConnections.Execute(connection, transaction, """
            DELETE FROM main.extension_images AS i WHERE extension_id=$0 AND NOT EXISTS(
                SELECT 1 FROM main.extension_documents d,json_each(d.images_json) link
                WHERE d.extension_id=i.extension_id AND link.value=i.image_id);
            """, extensionId);
        using var totals = DatabaseConnections.Command(connection, transaction,
            "SELECT COUNT(*),COALESCE(SUM(size_bytes),0) FROM main.extension_images WHERE extension_id=$0;", extensionId);
        using var row = totals.ExecuteReader();
        if (!row.Read() || row.GetInt64(0) > 32 || row.GetInt64(1) > 268435456)
            throw new IOException("extension_image_inventory_limit");
        return commit;
    }

    internal static void SetLinks(SqliteConnection connection, SqliteTransaction transaction, string extensionId,
        string documentName, IEnumerable<string> ids) => DatabaseConnections.Execute(connection, transaction,
        "UPDATE main.extension_documents SET images_json=$0 WHERE extension_id=$1 AND name=$2;",
        JsonSerializer.Serialize(ids.Order(StringComparer.Ordinal)), extensionId, documentName);

    private static void Insert(SqliteConnection connection, SqliteTransaction transaction,
        Guid operation, string extensionId, ExtensionImageContent addition)
    {
        var info = addition.Info;
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO main.extension_images(extension_id,image_id,content_type,size_bytes,operation_id,width,height,content)
            VALUES($0,$1,$2,$3,$4,$5,$6,$7) ON CONFLICT(extension_id,image_id) DO NOTHING;
            """, extensionId, info.Id, info.ContentType, info.SizeBytes, operation, info.Width, info.Height, addition.Content.ToArray());
    }

    private static void RequireMetadata(ExtensionImageInfo info)
    {
        ExtensionImageBytes.RequireId(info.Id);
        if (info.ContentType is not ("image/png" or "image/jpeg" or "image/webp") || info.SizeBytes is < 1 or > 8388608 ||
            info.Width is < 1 or > 8192 || info.Height is < 1 or > 8192) throw new IOException("extension_image_metadata_unrecognized");
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string extensionId)
    {
        var command = connection.CreateCommand(); command.Transaction = transaction;
        command.Parameters.AddWithValue("$extension", extensionId); return command;
    }
}
