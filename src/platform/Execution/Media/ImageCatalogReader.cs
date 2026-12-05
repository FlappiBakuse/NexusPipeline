using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Core.Execution;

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

internal sealed record ImageCatalogEntry(ImageCatalogItem Item, BlobReference Source,
    BlobReference? Root, BlobReference Result, BlobReference? Png);
internal sealed record ImageCatalogSnapshot(AttemptReceipt Receipt, long TerminalRevision, string TerminalSha256,
    IReadOnlyList<ImageCatalogEntry> Entries)
{
    internal required FrozenStartSource StartSource { get; init; }
    internal required IReadOnlyDictionary<Guid, ExecutionCaptureBinding> Bindings { get; init; }
    internal AttemptValidatedRead? ValidatedRead { get; init; }
}
