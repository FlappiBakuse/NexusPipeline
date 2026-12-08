using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Serialization;
using System.Collections.Immutable;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Extensibility.Protocol;
using WireFeed = NexusPipeline.Platform.Serialization.Protocol.UpdateFeed;

namespace NexusPipeline.Platform.Maintenance;

internal sealed class UpdateFeedVerifier(UpdateTrustPolicy trust)
{
    internal VerifiedUpdateFeed Verify(ReadOnlyMemory<byte> original, ReadOnlyMemory<byte> signature, HostUpdateChannel channel)
    {
        try { return VerifiedUpdateFeed.Verify(this, original, signature, channel); }
        catch (Exception error) when (error is JsonException or CryptographicException or FormatException or ArgumentException or InvalidOperationException)
        { throw new IOException("update_feed_signature_invalid", error); }
    }

    internal T VerifyCore<T>(ReadOnlyMemory<byte> original, ReadOnlyMemory<byte> signature, HostUpdateChannel channel,
        Func<HostUpdateFeed, string, byte[], byte[], T> accept)
    {
        var bytes = Own(original); var detachedBytes = Own(signature);
        var signed = StrictJson.ReadFrozen<DetachedSignature>(detachedBytes);
        if (signed.Format != "nexus.detached.signature" || signed.Version != 1 ||
            signed.Algorithm != "ecdsa-p256-sha256" || signed.Encoding != "base64-p1363" || signed.Signature.Length != 88)
            throw Invalid();
        var proof = Convert.FromBase64String(signed.Signature);
        if (proof.Length != 64 || Convert.ToBase64String(proof) != signed.Signature) throw Invalid();
        var key = signed.KeyId;
        trust.Verify(key, bytes, proof);
        var feed = new UpdateFeedCodec().Read(bytes, channel);
        UpdateFeedPolicy.Require(feed.Identity, trust.Floor(channel), null);
        foreach (var release in feed.Releases)
        {
            trust.RequireArtifact(release.Artifact.Url);
            trust.RequireStore(release.StoreBinding);
        }
        return accept(feed, key, bytes, detachedBytes);
    }

    internal long Floor(HostUpdateChannel channel) => trust.Floor(channel);
    internal bool CanRead(HostUpdateRelease release) =>
        AutomaticUpdatePolicy.CompareVersions(release.MinReaderVersion, trust.ReaderVersion) <= 0;
    internal string PayloadProfile => trust.PayloadProfile;
    private static byte[] Own(ReadOnlyMemory<byte> input)
    {
        if (input.Length is < 1 or > StrictJson.MaximumBytes || input.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) throw Invalid();
        return input.ToArray();
    }
    private static IOException Invalid() => new("update_feed_signature_invalid");
}

internal sealed class VerifiedUpdateFeed
{
    private readonly byte[] _feed, _signature;
    internal HostUpdateFeed Feed { get; }
    internal string KeyId { get; }

    private VerifiedUpdateFeed(HostUpdateFeed feed, string keyId, byte[] original, byte[] signature)
    { Feed = feed; KeyId = keyId; _feed = original.ToArray(); _signature = signature.ToArray(); }

    internal static VerifiedUpdateFeed Verify(UpdateFeedVerifier verifier, ReadOnlyMemory<byte> original,
        ReadOnlyMemory<byte> signature, HostUpdateChannel channel) =>
        verifier.VerifyCore(original, signature, channel, (feed, key, f, s) => new VerifiedUpdateFeed(feed, key, f, s));

    internal byte[] FeedBytes() => _feed.ToArray();
    internal byte[] SignatureBytes() => _signature.ToArray();
}

internal sealed class UpdateFeedCodec
{
    internal HostUpdateFeed Read(ReadOnlyMemory<byte> original, HostUpdateChannel channel)
    {
        if (original.Length is < 1 or > StrictJson.MaximumBytes || original.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) throw Invalid();
        var bytes = original.ToArray();
        var wire = StrictJson.ReadFrozen<WireFeed>(bytes);
        if (wire.Format != "nexus.update.feed" || wire.Version != 1 || wire.Channel != Wire(channel) ||
            !ControlRequestJson.Revision(wire.Sequence, 1) || wire.Releases is not { Count: >= 1 and <= 200 }) throw Invalid();
        var identity = new UpdateFeedIdentity(channel, wire.Sequence, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        UpdateFeedPolicy.Require(identity, 1, null);
        var versions = new HashSet<string>(StringComparer.Ordinal);
        var artifacts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var releaseIds = new HashSet<long>(); var assetIds = new HashSet<long>();
        var releases = ImmutableArray.CreateBuilder<HostUpdateRelease>();
        foreach (var item in wire.Releases)
        {
            if (item is null) throw Invalid();
            var version = item.HostVersion;
            var minimum = item.MinReaderVersion;
            var artifact = item.Artifact;
            var store = item.StoreBinding;
            if (!AutomaticUpdatePolicy.IsValidVersion(version) || !AutomaticUpdatePolicy.IsValidVersion(minimum) ||
                channel == HostUpdateChannel.Stable && version.Contains('-') || !versions.Add(version) ||
                !ValidHttps(artifact.Url) || !artifacts.Add(artifact.Url) || artifact.SizeBytes is < 1 or > 1073741824 ||
                !ControlRequestJson.Digest(artifact.Sha256) || !ControlRequestJson.Digest(item.PayloadManifestSha256) ||
                !ControlRequestJson.Revision(item.ReleaseId, 1) || !releaseIds.Add(item.ReleaseId) ||
                !ControlRequestJson.Revision(item.AssetId, 1) || !assetIds.Add(item.AssetId) ||
                !Guid.TryParseExact(store.GenerationId, "D", out var generation) ||
                !ControlRequestJson.Revision(store.Sequence, 1) || !ValidHttps(store.CatalogUrl) ||
                !ValidHttps(store.SignatureUrl) || !ControlRequestJson.Digest(store.CatalogSha256) ||
                !StrictJson.ReadUtc(item.PublishedAt, out var published)) throw Invalid();
            var binding = new UpdateStoreBinding(store.Channel switch
                { "stable" => ExtensionStoreChannel.Stable, "develop" => ExtensionStoreChannel.Develop, _ => throw Invalid() },
                generation, store.Sequence, store.CatalogUrl, store.CatalogSha256, store.SignatureUrl);
            releases.Add(new(version, minimum, new(artifact.Url, artifact.SizeBytes, artifact.Sha256),
                item.PayloadManifestSha256, published, binding, item.ReleaseId, item.AssetId));
        }
        return new(identity, releases.ToImmutable());
    }

    private static bool ValidHttps(string value) =>
        value.StartsWith("https://", StringComparison.Ordinal) && value.Length <= 2048 &&
        value.All(character => character is > ' ' and < '\u007f') &&
        Uri.IsWellFormedUriString(value, UriKind.Absolute) &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && !string.IsNullOrEmpty(uri.Host);

    private static string Wire(HostUpdateChannel value) => value switch
    { HostUpdateChannel.Stable => "stable", HostUpdateChannel.Prerelease => "prerelease", _ => throw Invalid() };
    private static IOException Invalid() => new("update_feed_shape_invalid");
}
