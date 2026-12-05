using System.Globalization;
using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed record IndexedRunImage(ImageCatalogItem Item, string? RelativePath);

internal static class RunImageIndex
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static void Index(SqliteConnection connection, SqliteTransaction transaction, IndexedRunImage image)
    {
        Require(image);
        using var command = DatabaseConnections.Command(connection, transaction, """
            INSERT INTO run_images VALUES($run,$attempt,$position,$capture,$json)
            ON CONFLICT(run_id,attempt_id,position) DO UPDATE SET record_json=excluded.record_json
            WHERE run_images.record_json=excluded.record_json;
            """);
        var item = image.Item;
        command.Parameters.AddWithValue("$run", item.Key.RunId.ToString("D"));
        command.Parameters.AddWithValue("$attempt", item.Key.AttemptId.ToString("D"));
        command.Parameters.AddWithValue("$position", item.Position);
        command.Parameters.AddWithValue("$capture", item.Key.CaptureId.ToString("D"));
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(image, Json));
        if (command.ExecuteNonQuery() != 1) throw Invalid();
    }

    internal static IReadOnlyList<IndexedRunImage> Read(RuntimeInstance instance, Guid run, Guid attempt)
    {
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        using var command = DatabaseConnections.Command(connection, null, """
            SELECT position,capture_id,record_json FROM run_images WHERE run_id=$run AND attempt_id=$attempt ORDER BY position;
            """);
        command.Parameters.AddWithValue("$run", run.ToString("D"));
        command.Parameters.AddWithValue("$attempt", attempt.ToString("D"));
        using var rows = command.ExecuteReader();
        var images = new List<IndexedRunImage>();
        while (rows.Read())
        {
            var image = JsonSerializer.Deserialize<IndexedRunImage>(rows.GetString(2), Json) ?? throw Invalid();
            Require(image);
            if (image.Item.Position != images.Count || image.Item.Position != rows.GetInt32(0) ||
                image.Item.Key.CaptureId.ToString("D") != rows.GetString(1) ||
                image.Item.Key.RunId != run || image.Item.Key.AttemptId != attempt) throw Invalid();
            images.Add(image);
        }
        return images;
    }

    internal static IndexedRunImage Decode(string json)
    {
        var image = JsonSerializer.Deserialize<IndexedRunImage>(json, Json) ?? throw Invalid();
        Require(image);
        return image;
    }

    internal static FileStream OpenVerified(RuntimeInstance instance, IndexedRunImage image)
    {
        if (image is not { RelativePath: { } path, Item.SizeBytes: { } size }) throw Invalid();
        var stream = new FileStream(PathFor(instance, path), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 65536);
        try
        {
            if (stream.Length != size || Convert.ToHexStringLower(SHA256.HashData(stream)) != image.Item.ImageSha256)
                throw Invalid();
            stream.Position = 0;
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    internal static string PathFor(RuntimeInstance instance, string relative)
    {
        var parts = relative.Split('/');
        if (parts is not ["data", "screenshots", var date, var directory, var name] ||
            !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            !RuntimeFileNames.IsLeaf(directory) || !RuntimeFileNames.IsLeaf(name) || !name.EndsWith(".png", StringComparison.Ordinal))
            throw Invalid();
        return PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(new RuntimeLayout(instance).Screenshots, date, directory, name));
    }

    internal static void Require(IndexedRunImage image)
    {
        var item = image.Item;
        ImageCatalogPolicy.Validate(item.Key);
        if (item.Position is < 0 or > 4095 || item.InvocationOrdinal is < 1 or > 99 || !Enum.IsDefined(item.Outcome) ||
            !FileTreePolicy.Digest(item.SourceSha256) || !FileTreePolicy.Digest(item.ResultSha256) ||
            item.RootSha256 is { } root && !FileTreePolicy.Digest(root) ||
            item.Outcome == RunImageOutcome.Captured && (image.RelativePath is null || !FileTreePolicy.Digest(item.ImageSha256) ||
                item.SizeBytes is not (>= 57 and <= ExecutionCaptureInputs.MaximumPngBytes) || item.Width is not (>= 1 and <= 8192) ||
                item.Height is not (>= 1 and <= 8192)) ||
            item.Outcome == RunImageOutcome.Unavailable && (image.RelativePath is not null || item.ImageSha256 is not null || item.SizeBytes is not null))
            throw Invalid();
    }

    internal static IOException Invalid() => new("record_image_catalog_unbound");
}
