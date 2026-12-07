using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Notifications;

internal sealed class NotificationAttachment : IDisposable
{
    private readonly Stream _held;
    private readonly IDisposable _retention;
    internal string FileName { get; }
    internal string ContentType { get; }
    internal long SizeBytes { get; }

    private NotificationAttachment(Stream held, IDisposable retention, RecordAsset asset)
    {
        _held = held;
        _retention = retention;
        FileName = asset.Sha256 + ".png";
        ContentType = "image/png";
        SizeBytes = asset.SizeBytes;
    }

    internal static NotificationAttachment? Open(RuntimeInstance instance, RecordAsset? asset)
    {
        if (asset is null) return null;
        asset.Validate();
        if (asset.Kind != RecordAssetKind.Screenshot) throw new IOException("notification_attachment_unavailable");
        var retention = RunMediaRetention.Hold(instance, asset.RunId);
        try
        {
            using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
            var indexed = NotificationAssets.Find(connection, null, asset.RunId, asset.Sha256);
            if (indexed is null || indexed.Item.SizeBytes != asset.SizeBytes) throw new IOException("notification_attachment_unavailable");
            return new(RunImageIndex.OpenVerified(instance, indexed), retention, asset);
        }
        catch { retention.Dispose(); throw; }
    }

    internal Stream OpenRead()
    {
        _held.Position = 0;
        return new BorrowedStream(_held);
    }

    public void Dispose()
    {
        try { _held.Dispose(); }
        finally { _retention.Dispose(); }
    }

    private sealed class BorrowedStream(Stream source) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => source.CanSeek;
        public override bool CanWrite => false;
        public override long Length => source.Length;
        public override long Position { get => source.Position; set => source.Position = value; }
        public override int Read(byte[] buffer, int offset, int count) => source.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => source.Read(buffer);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => source.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => source.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => source.Seek(offset, origin);
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { }
    }
}

internal static class NotificationAssets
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
            throw new IOException("notification_attachment_unavailable");
        return image;
    }
}
