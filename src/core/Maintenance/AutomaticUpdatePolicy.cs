using System.Text.RegularExpressions;
using System.Collections.Immutable;
using NexusPipeline.Core.Extensions;

namespace NexusPipeline.Core.Maintenance;

public static class AutomaticUpdatePolicy
{
    public static TimeSpan FirstCheckDelay => TimeSpan.FromSeconds(5);
    public static TimeSpan CheckInterval => TimeSpan.FromHours(12);
    private static readonly Regex VersionShape = new(@"^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-(beta|rc)\.([1-9][0-9]*))?\z",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    public static bool IsValidVersion(string? value) => value is { Length: >= 1 and <= 80 } && VersionShape.IsMatch(value);

    public static int CompareVersions(string left, string right)
    {
        var a = Parse(left);
        var b = Parse(right);
        for (var index = 1; index <= 3; index++)
        {
            var comparison = Number(a.Groups[index].Value, b.Groups[index].Value);
            if (comparison != 0) return comparison;
        }
        var rank = Rank(a.Groups[4].Value).CompareTo(Rank(b.Groups[4].Value));
        return rank != 0 ? rank : Number(a.Groups[5].Value, b.Groups[5].Value);
    }

    public static bool ShouldApplyPending(HostUpdateTiming timing, bool presentAtStartup, bool startupPass)
        => timing == HostUpdateTiming.NextStartup ? presentAtStartup && startupPass :
            timing == HostUpdateTiming.WhenIdle && !startupPass;

    public static HostUpdateRelease? LatestReachableRelease(HostUpdateFeed feed, string currentVersion)
    {
        HostUpdateRelease? latest = null;
        foreach (var release in feed.Releases)
        {
            if (CompareVersions(release.HostVersion, currentVersion) > 0 &&
                CompareVersions(release.MinReaderVersion, currentVersion) <= 0 &&
                (latest is null || CompareVersions(release.HostVersion, latest.HostVersion) > 0))
                latest = release;
        }
        return latest;
    }

    public static bool ShouldUpgradeExtension(string candidateVersion, string installedVersion, bool identicalContent,
        bool candidateIsDevelop, bool installedFromDevelop)
    {
        if (identicalContent) return false;
        var comparison = CompareVersions(candidateVersion, installedVersion);
        return comparison > 0 || comparison == 0 && (candidateIsDevelop || installedFromDevelop);
    }

    private static Match Parse(string value)
    {
        if (value is not { Length: >= 1 and <= 80 }) throw new ArgumentException("update_version_invalid");
        var match = VersionShape.Match(value);
        return match.Success ? match : throw new ArgumentException("update_version_invalid");
    }
    private static int Rank(string value) => value switch { "beta" => 0, "rc" => 1, "" => 2, _ => throw new ArgumentException("update_version_invalid") };
    private static int Number(string left, string right) => left.Length != right.Length
        ? left.Length.CompareTo(right.Length) : StringComparer.Ordinal.Compare(left, right);
}

public enum HostUpdateChannel { Stable, Prerelease }
public sealed record UpdateFeedIdentity(HostUpdateChannel Channel, long Sequence, string Sha256);
public sealed record HostUpdateArtifact(string Url, long SizeBytes, string Sha256);
public sealed record UpdateStoreBinding(ExtensionStoreChannel Channel, Guid GenerationId, long Sequence,
    string CatalogUrl, string CatalogSha256, string SignatureUrl);
public sealed record HostUpdateRelease(string HostVersion, string MinReaderVersion, HostUpdateArtifact Artifact,
    string PayloadManifestSha256, DateTimeOffset PublishedAt, UpdateStoreBinding StoreBinding, long ReleaseId, long AssetId)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? ReleaseNotes { get; init; }
}
public sealed record HostUpdateFeed(UpdateFeedIdentity Identity, ImmutableArray<HostUpdateRelease> Releases);

public static class UpdateFeedPolicy
{
    public const long MaximumSequence = 9007199254740991;

    public static void Require(UpdateFeedIdentity proposed, long minimumSequence, UpdateFeedIdentity? accepted)
    {
        if (proposed is null || !Enum.IsDefined(proposed.Channel) || proposed.Sequence is < 1 or > MaximumSequence ||
            !Digest(proposed.Sha256) || minimumSequence is < 1 or > MaximumSequence)
            throw new ArgumentException("update_feed_identity_invalid");
        if (proposed.Sequence < minimumSequence) throw new InvalidOperationException("update_feed_below_release_floor");
        if (accepted is null) return;
        if (accepted.Channel != proposed.Channel || accepted.Sequence is < 1 or > MaximumSequence || !Digest(accepted.Sha256))
            throw new ArgumentException("update_feed_watermark_invalid");
        if (proposed.Sequence < accepted.Sequence) throw new InvalidOperationException("update_feed_rollback");
        if (proposed.Sequence == accepted.Sequence && proposed.Sha256 != accepted.Sha256)
            throw new InvalidOperationException("update_feed_equivocation");
    }

    private static bool Digest(string value) => value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}

public enum HostUpdateTiming { Now, NextStartup, WhenIdle }
public enum UpdateWindowMode { Desktop, Browser, Headless }
public sealed record UpdateWindowIntent(UpdateWindowMode Mode, bool Visible, string Route);
public enum HostUpdateState { Pending, Starting, Completed, Cancelled, Quarantined }
public enum HostUpdateOutcome { Updated, OriginalRestored, NotExecuted }
public sealed record HostUpdateRequest(Guid OperationId, string Subject, UpdateFeedIdentity Feed, string HostVersion,
    HostUpdateTiming Timing, UpdateWindowIntent Window);
public sealed record HostUpdateOperation(Guid OperationId, string HostVersion, HostUpdateTiming Timing, HostUpdateState State,
    Guid? JournalId, HostUpdateOutcome? Outcome);
