using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Storage.Execution;
using NexusPipeline.Platform.Storage.Records;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage.Notifications;

internal static class NotificationReceiptAssets
{
    internal static RecordAsset? ReadPublished(SqliteConnection connection, SqliteTransaction transaction, Guid runId)
    {
        var image = Find(connection, transaction, runId, null);
        if (image is null) return null;
        var asset = new RecordAsset(runId, image.Item.ImageSha256!, image.Item.SizeBytes!.Value, RecordAssetKind.Screenshot);
        asset.Validate();
        return asset;
    }

    internal static IndexedRunImage? Find(SqliteConnection connection, SqliteTransaction? transaction, Guid runId,
        string? digest)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT record_json FROM main.run_images WHERE run_id=$run
                AND json_extract(record_json,'$.relativePath') IS NOT NULL
                AND ($digest IS NULL OR json_extract(record_json,'$.item.imageSha256')=$digest)
                AND NOT EXISTS(SELECT 1 FROM main.run_media_retirements WHERE run_id=$run AND kind=$kind)
            ORDER BY json_extract(record_json,'$.item.imageSha256'),attempt_id,position LIMIT 1;
            """);
        command.Parameters.AddWithValue("$run", runId.ToString("D"));
        command.Parameters.AddWithValue("$digest", (object?)digest ?? DBNull.Value);
        command.Parameters.AddWithValue("$kind", (int)RetirementContentKind.Images);
        var image = command.ExecuteScalar() is string json ? RunImageIndex.Decode(json) : null;
        if (image is not null && (image.Item.Key.RunId != runId || digest is not null && image.Item.ImageSha256 != digest))
            throw NotificationReceiptCodec.Invalid();
        return image;
    }
}
