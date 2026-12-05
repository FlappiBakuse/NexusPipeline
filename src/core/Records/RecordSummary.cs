using NexusPipeline.Core.Execution;

namespace NexusPipeline.Core.Records;

public sealed record RecordSummaryQuery(DateTimeOffset From, DateTimeOffset Until, int OffsetMinutes,
    Guid? UserId, BusinessOutcome? Business, Guid? AfterUserId, LifecycleOutcome? Lifecycle)
{
    public void Validate()
    {
        if (From < DateTimeOffset.MinValue.AddHours(14) || Until > DateTimeOffset.MaxValue.AddHours(-14) ||
            From.Offset != TimeSpan.Zero || Until.Offset != TimeSpan.Zero ||
            Until <= From || Until - From > TimeSpan.FromDays(366) || OffsetMinutes is < -840 or > 840 ||
            UserId == Guid.Empty || AfterUserId == Guid.Empty || Business is { } business && !Enum.IsDefined(business) ||
            Lifecycle is { } lifecycle && (!Enum.IsDefined(lifecycle) || lifecycle is LifecycleOutcome.NotStarted or LifecycleOutcome.Running))
            throw new ArgumentException("record_summary_query_invalid");
    }
}

public sealed record RecordTotals(long Runs, long Succeeded, long Failed, long Cancelled, long Unverified,
    long MeasuredCount, long MeasuredMilliseconds, long LowerBoundCount, long UnknownDurationCount);
public sealed record RecordDay(string Date, RecordTotals Totals);
public sealed record RecordUser(Guid? UserId, RecordTotals Totals);
public sealed record RecordDaySummary(RecordTotals Totals, IReadOnlyList<RecordDay> Days);
public sealed record RecordUserPage(IReadOnlyList<RecordUser> Users, Guid? NextUserId);
public sealed record RecordSummary(RecordTotals Totals, IReadOnlyList<RecordDay> Days,
    IReadOnlyList<RecordUser> Users, Guid? NextUserId);

public sealed record BindingTaskSummary(Guid BindingId, Guid UserId, Guid ScriptId, Guid? RunId,
    DateTimeOffset? EndedAt, string Tone, string Reason);

public enum RecordAssetKind { Screenshot, Log, Attachment }

public sealed record RecordAsset(Guid RunId, string Sha256, long SizeBytes, RecordAssetKind Kind)
{
    public void Validate()
    {
        if (RunId == Guid.Empty || SizeBytes is < 0 or > 1_073_741_824 || !Enum.IsDefined(Kind) || Sha256.Length != 64 ||
            Sha256.Any(character => character is not (>= 'a' and <= 'f' or >= '0' and <= '9')))
            throw new ArgumentException("record_asset_invalid");
    }
}

public sealed record RecordAssetCursor(string Sha256, RecordAssetKind Kind);
public sealed record RecordAssetPage(IReadOnlyList<RecordAsset> Items, RecordAssetCursor? Next);

public interface IAssetContentStore
{
    Stream OpenVerified(RecordAsset asset);
}

public enum RecordContentAvailability { Available, PartiallyRetired, Retired }

public sealed class RetiredContentException() : IOException("record_content_retired");

public enum RunImageOutcome { Captured, Unavailable }
public sealed record RunImageKey(Guid RunId, Guid AttemptId, string StepId, Guid CaptureId);
public sealed record ImageCatalogQuery(Guid RunId, Guid AttemptId, int AfterPosition, int Limit);
public sealed record ImageCatalogItem(int Position, RunImageKey Key, RunImageOutcome Outcome, string ReasonCode,
    int? Width, int? Height, string SourceSha256, string? RootSha256, string ResultSha256,
    string? ImageSha256, long? SizeBytes)
{
    public RecordContentAvailability ContentAvailability { get; init; }
    public int InvocationOrdinal { get; init; } = 1;
}
public sealed record ImageCatalogPage(IReadOnlyList<ImageCatalogItem> Items, int? NextPosition);

public interface IRunImageCatalog
{
    ImageCatalogPage ReadPage(ImageCatalogQuery query);
    Stream OpenOriginal(RunImageKey key, string resultSha256);
}

public static class ImageCatalogPolicy
{
    public static void Validate(ImageCatalogQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.RunId == Guid.Empty || query.AttemptId == Guid.Empty || query.AfterPosition is < -1 or > 4095 ||
            query.Limit is < 1 or > 100) throw new ArgumentException("record_image_query_invalid");
    }

    public static void Validate(RunImageKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.RunId == Guid.Empty || key.AttemptId == Guid.Empty || key.CaptureId == Guid.Empty ||
            key.StepId is not { Length: > 0 and <= 120 } || key.StepId.Any(character =>
                character is not (>= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_' or '.')))
            throw new ArgumentException("record_image_query_invalid");
    }
}
