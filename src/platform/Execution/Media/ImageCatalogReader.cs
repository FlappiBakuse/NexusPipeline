using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;
using System.Globalization;
using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using System.Runtime.Versioning;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Media;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Platform.Execution;

public sealed class ImageCatalogReader(RuntimeInstance instance, NexusStateDatabase database) : IRunImageCatalog
{
    public ImageCatalogPage ReadPage(ImageCatalogQuery query)
    {
        ImageCatalogPolicy.Validate(query);
        RequireTerminal(query.RunId, query.AttemptId);
        using var lease = RunMediaRetention.Hold(instance, query.RunId);
        var availability = RunMediaRetention.IsRetired(instance, query.RunId, RetirementContentKind.Images)
            ? RecordContentAvailability.Retired : RecordContentAvailability.Available;
        var rows = RunImageIndex.Read(instance, query.RunId, query.AttemptId);
        var visible = rows.Skip(query.AfterPosition + 1).Take(query.Limit + 1).ToArray();
        var page = visible.Take(query.Limit)
            .Select(row => row.Item with { ContentAvailability = row.RelativePath is null ? row.Item.ContentAvailability : availability }).ToArray();
        return new(page, visible.Length > page.Length ? page[^1].Position : null);
    }

    public Stream OpenOriginal(RunImageKey key, string resultSha256)
    {
        ImageCatalogPolicy.Validate(key);
        if (!FileTreePolicy.Digest(resultSha256)) throw RunImageIndex.Invalid();
        RequireTerminal(key.RunId, key.AttemptId);
        var lease = RunMediaRetention.Hold(instance, key.RunId);
        FileStream? stream = null;
        try
        {
            if (RunMediaRetention.IsRetired(instance, key.RunId, RetirementContentKind.Images))
                throw new RetiredContentException();
            var row = RunImageIndex.Read(instance, key.RunId, key.AttemptId).SingleOrDefault(image =>
                image.Item.Key == key && image.Item.ResultSha256 == resultSha256);
            if (row is not { RelativePath: { } relative, Item.SizeBytes: { } size }) throw RunImageIndex.Invalid();
            stream = RunImageIndex.OpenVerified(instance, row);
            return new RunLogReadStream(stream, [new(relative, 0, size)], lease);
        }
        catch
        {
            stream?.Dispose();
            lease.Dispose();
            throw;
        }
    }

    private void RequireTerminal(Guid run, Guid attempt)
    {
        if (RunSummaryArchive.ReadIndexed(instance, run) is { } summary)
        {
            if (!summary.Attempts.Any(item => item.Facts.AttemptId == attempt)) throw RunImageIndex.Invalid();
            return;
        }
        if (new AttemptReceiptStore(database).Read(attempt)?.Facts.RunId != run) throw RunImageIndex.Invalid();
    }
}

internal static class ImageCatalogInventory
{
    internal static void VerifyCatalog(NexusStateDatabase database)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM run_images i JOIN attempt_receipts a USING(attempt_id) WHERE i.run_id<>a.run_id);";
        if ((long)command.ExecuteScalar()! != 0) throw RunImageIndex.Invalid();
    }
}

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
            SELECT record_json FROM run_images WHERE run_id=$run AND attempt_id=$attempt ORDER BY position;
            """);
        command.Parameters.AddWithValue("$run", run.ToString("D"));
        command.Parameters.AddWithValue("$attempt", attempt.ToString("D"));
        using var rows = command.ExecuteReader();
        var images = new List<IndexedRunImage>();
        while (rows.Read())
        {
            var image = Decode(rows.GetString(0));
            if (image.Item.Position != images.Count || image.Item.Key.RunId != run || image.Item.Key.AttemptId != attempt)
                throw Invalid();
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
            if (stream.Length != size) throw Invalid();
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

[SupportedOSPlatform("windows")]
internal sealed class WindowCaptureSession(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
    InstanceLease lease, ExecutionPlan total, StepEvidenceBinding primary, int invocation, Guid id,
    IExecutionCaptureProcess process, TimeSpan stopTimeout) : IDisposable
{
    private bool _attempted, _published;
    private CancellationToken _cancellation;

    internal async Task FinishBeforeAsync(CancellationToken cancellation)
    {
        if (_attempted) return;
        _attempted = true;
        _cancellation = cancellation;
        await process.CaptureAsync(stopTimeout, cancellation).ConfigureAwait(false);
    }

    internal void PublishAfterParent() => lease.PublishExecution(() =>
    {
        if (_published || !_attempted) return;
        IReadOnlyList<CapturePngSpool> frames = [];
        if (!_cancellation.IsCancellationRequested)
            try { frames = process.ReadFrames(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException) { }
        Publish(frames, frames.Count == 0 ? "execution_capture_unavailable" : "execution_capture_frame_verified");
        _published = true;
    });

    private void Publish(IReadOnlyList<CapturePngSpool> frames, string reason)
    {
        var source = primary.PlanDigest;
        var location = RunFileLocation.FromJournal(instance, database, contracts, primary.ParentJournalId) ?? throw RunImageIndex.Invalid();
        var existing = RunImageIndex.Read(instance, primary.RunId, primary.AttemptId);
        if (existing.Any(item => item.Item.Key.CaptureId == id)) throw RunImageIndex.Invalid();
        var images = new List<IndexedRunImage>();
        var staged = new List<(string Staging, string Target)>();
        var installed = new List<string>();
        var published = false;
        try
        {
            if (frames.Count == 0) Add(id, null, null, null, null, null);
            else
            {
                var directory = location.Screenshots(instance);
                Directory.CreateDirectory(directory);
                var stem = Path.GetFileName(RunFileLocation.ArtifactStem(instance, database, contracts, primary, total));
                long bytes = 0;
                var ordinal = 0;
                for (var index = 0; index < frames.Count; index++)
                {
                    string target;
                    do
                    {
                        target = Path.Combine(directory, FormattableString.Invariant($"{stem}_{++ordinal:D3}.png"));
                    } while (ordinal < 999 && File.Exists(target));
                    if (ordinal > 999 || ordinal == 999 && File.Exists(target)) throw RunImageIndex.Invalid();
                    var staging = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    staged.Add((staging, target));
                    var value = frames[index].WritePng(staging);
                    bytes = checked(bytes + value.Size);
                    if (bytes > ExecutionCaptureInputs.MaximumBatchBytes) throw RunImageIndex.Invalid();
                    Add(CaptureFramePolicy.FrameId(id, index), Path.GetRelativePath(instance.RuntimeRoot, target).Replace('\\', '/'),
                        value.Image.Width, value.Image.Height, value.Size, value.Sha256);
                }
            }
            using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: false);
            using var transaction = connection.BeginTransaction();
            foreach (var image in images) RunImageIndex.Index(connection, transaction, image);
            foreach (var (staging, target) in staged)
            {
                File.Move(staging, target);
                installed.Add(target);
            }
            transaction.Commit();
            published = true;
        }
        finally
        {
            foreach (var item in staged) if (File.Exists(item.Staging)) File.Delete(item.Staging);
            if (!published) foreach (var target in installed) File.Delete(target);
        }

        void Add(Guid frameId, string? path, int? width, int? height, long? size, string? imageDigest)
        {
            var key = new RunImageKey(primary.RunId, primary.AttemptId, primary.StepId, frameId);
            string? root = null;
            var outcome = path is null ? RunImageOutcome.Unavailable : RunImageOutcome.Captured;
            var result = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { key, outcome, reason, size, imageDigest, source })));
            images.Add(new(new(existing.Count + images.Count, key, outcome, reason, width, height, source, root, result, imageDigest, size)
            { InvocationOrdinal = invocation }, path));
        }
    }

    public void Dispose() => process.Dispose();
}
