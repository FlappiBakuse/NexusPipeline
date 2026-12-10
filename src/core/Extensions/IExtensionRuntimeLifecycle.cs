using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Operations;
using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace NexusPipeline.Core.Extensions;

public sealed record ExtensionRuntimeState(string ExtensionId, long InstalledRevision, bool IsInstalled,
    bool DesiredEnabled, Guid? ActivationId, string? UnavailableReason)
{
    public bool IsUnofficial { get; init; }
    public bool IsDevelopmentManaged { get; init; }
    public string? PackageVersion { get; init; }
    public string? Kind { get; init; }
    public string? ArtifactName { get; init; }
    public IReadOnlyList<string> Capabilities { get; init; } = [];
    public ExtensionMetadata? Metadata { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? OperationId { get; init; }
}

public sealed record ExtensionRuntimeSelection(string ExtensionId, long ExpectedInstalledRevision, long ExpectedSettingsRevision);

public interface IExtensionRuntimeLifecycle
{
    IReadOnlyList<ExtensionRuntimeState> ReadStates();
    Task StartAsync(CancellationToken cancellationToken);
    Task<ExtensionRuntimeState> ReconcileAsync(ExtensionRuntimeSelection selection, CancellationToken acceptedHostCancellation);
    Task StopAsync(TimeSpan timeout);
}

public enum ExtensionApplyOutcome { Pending, NotExecuted, Installed, Removed, OriginalRestored, Enabled, Disabled, Rejected }

public sealed record ExtensionApplyState(OperationSnapshot Operation, string ExtensionId, JournalPhase Phase,
    ExtensionApplyOutcome Outcome, long? ResultInstalledRevision, bool? ResultIsInstalled, Guid? HistoricalActivationId)
{
    public ExtensionApplyAction? Action { get; init; }
}

public sealed record ExtensionOperationItem(Guid OperationId, DateTimeOffset CreatedAt, string ExtensionId,
    ExtensionApplyAction? Action, string Status, ExtensionApplyOutcome Outcome);
public sealed record ExtensionOperationPage(IReadOnlyList<ExtensionOperationItem> Items, int? NextOffset);

public interface IExtensionOperationQueries
{
    ExtensionApplyState? Read(Guid operationId, string subject);
    ExtensionOperationPage List(string subject, int offset, int limit);
}

public sealed record ExtensionCatalogView(ExtensionCatalogIdentity Identity, DateTimeOffset PublishedAt,
    ImmutableArray<ExtensionCatalogEntry> Entries);
public sealed record ExtensionCatalogDetails(ExtensionCatalogIdentity Identity, string ExtensionId,
    string PackageVersion, System.Text.Json.JsonElement Manifest, IReadOnlyDictionary<string, string> Documents);
public sealed record ExtensionApplyCommand(ExtensionApplyAction Action, string ExtensionId,
    long ExpectedInstalledRevision, long ExpectedSettingsRevision,
    ExtensionCatalogIdentity? Catalog, ExtensionCatalogEntry? Candidate);
public sealed record ExtensionApplyAccepted(Guid OperationId, Guid JournalId, string Status);

public interface IExtensionPackages
{
    bool HasReleaseTrust { get; }
    ExtensionCatalogView? ReadCached(ExtensionStoreChannel channel);
    Task<ExtensionCatalogDetails?> CatalogDetailsAsync(ExtensionCatalogIdentity identity, string extensionId,
        CancellationToken cancellationToken);
    Task<ExtensionCatalogView?> RefreshAsync(string subject, ExtensionStoreChannel channel, CancellationToken cancellationToken);
    Task<ExtensionApplyAccepted> ApplyAsync(Guid operationId, string subject, ExtensionApplyCommand request,
        CancellationToken clientCancellation);
    Task StopAsync(TimeSpan timeout);
}

public enum ExtensionStoreChannel { Stable, Develop }
public sealed record ExtensionCatalogIdentity(ExtensionStoreChannel Channel, Guid GenerationId, long Sequence, string Sha256);
public sealed record ExtensionCatalogWatermark(long Sequence, string Sha256);

public static class CatalogSequencePolicy
{
    public const long MaximumSequence = 9007199254740991;
    public static void Require(ExtensionCatalogIdentity candidate, long releaseFloor, ExtensionCatalogWatermark? accepted)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        if (!Enum.IsDefined(candidate.Channel) || candidate.GenerationId == Guid.Empty ||
            !Sequence(candidate.Sequence) || !Sequence(releaseFloor) || !Digest(candidate.Sha256) ||
            accepted is not null && (!Sequence(accepted.Sequence) || !Digest(accepted.Sha256)))
            throw new ArgumentException("extension_catalog_identity_invalid");
        if (candidate.Sequence < releaseFloor || accepted is not null &&
            (candidate.Sequence < accepted.Sequence || candidate.Sequence == accepted.Sequence && candidate.Sha256 != accepted.Sha256))
            throw new InvalidOperationException("extension_catalog_rollback_rejected");
    }

    private static bool Sequence(long value) => value is >= 1 and <= MaximumSequence;
    private static bool Digest(string value) => value is { Length: 64 } &&
        value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}

public sealed record ExtensionCatalogEntry(string ExtensionId, string ArtifactName, string PackageVersion,
    string Kind, string MinHostVersion, string SdkVersion, string ArtifactUrl, long ArtifactBytes,
    string ArtifactSha256, string ManifestSha256)
{
    public ExtensionMetadata? Metadata { get; init; }
}

public sealed record ExtensionLocaleText(string DisplayName, string GameName, string Summary);
public sealed record ExtensionMetadata(string DefaultLocale, string DisplayName, string GameName, string Summary,
    string? Author, ImmutableArray<string> Tags, ImmutableDictionary<string, ExtensionLocaleText> Locales,
    DateTimeOffset? CreatedAt, DateTimeOffset? UpdatedAt)
{
    public bool Equals(ExtensionMetadata? other) => other is not null && DefaultLocale == other.DefaultLocale &&
        DisplayName == other.DisplayName && GameName == other.GameName && Summary == other.Summary && Author == other.Author &&
        CreatedAt == other.CreatedAt && UpdatedAt == other.UpdatedAt && Tags.SequenceEqual(other.Tags, StringComparer.Ordinal) &&
        Locales.Count == other.Locales.Count && Locales.All(pair => other.Locales.TryGetValue(pair.Key, out var text) && text == pair.Value);

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(DefaultLocale); hash.Add(DisplayName); hash.Add(GameName); hash.Add(Summary); hash.Add(Author);
        hash.Add(CreatedAt); hash.Add(UpdatedAt);
        foreach (var tag in Tags) hash.Add(tag, StringComparer.Ordinal);
        foreach (var pair in Locales.OrderBy(pair => pair.Key, StringComparer.Ordinal)) { hash.Add(pair.Key); hash.Add(pair.Value); }
        return hash.ToHashCode();
    }
}
