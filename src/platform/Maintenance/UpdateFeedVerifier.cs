using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Serialization;
using System.Collections.Immutable;
using System.Globalization;
using NexusPipeline.Core.Extensions;

namespace NexusPipeline.Platform.Maintenance;

internal sealed class UpdateFeedVerifier(ContractReader contracts, UpdateTrustPolicy trust)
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
        // lint-allow: PERF_NO_RUNTIME_JSON_SCHEMA - Validate the untrusted detached update signature envelope before verification.
        using var detached = contracts.Read(detachedBytes, "detached-signature.schema.json");
        var signed = detached.RootElement;
        if (signed.GetProperty("algorithm").GetString() != "ecdsa-p256-sha256" ||
            signed.GetProperty("encoding").GetString() != "base64-p1363") throw Invalid();
        var encoded = signed.GetProperty("signature").GetString()!;
        var proof = Convert.FromBase64String(encoded);
        if (proof.Length != 64 || Convert.ToBase64String(proof) != encoded) throw Invalid();
        var key = signed.GetProperty("keyId").GetString()!;
        trust.Verify(key, bytes, proof);
        var feed = new UpdateFeedCodec(contracts).Read(bytes, channel);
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

internal sealed class UpdateFeedCodec(ContractReader contracts)
{
    internal HostUpdateFeed Read(ReadOnlyMemory<byte> original, HostUpdateChannel channel)
    {
        if (original.Length is < 1 or > StrictJson.MaximumBytes || original.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) throw Invalid();
        var bytes = original.ToArray();
        // lint-allow: PERF_NO_RUNTIME_JSON_SCHEMA - Validate untrusted update feed bytes before interpreting release metadata.
        using var document = contracts.Read(bytes, "update-feed.schema.json");
        var root = document.RootElement;
        if (root.GetProperty("channel").GetString() != Wire(channel)) throw Invalid();
        var identity = new UpdateFeedIdentity(channel, root.GetProperty("sequence").GetInt64(),
            Convert.ToHexStringLower(SHA256.HashData(bytes)));
        UpdateFeedPolicy.Require(identity, 1, null);
        var versions = new HashSet<string>(StringComparer.Ordinal);
        var artifacts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var releaseIds = new HashSet<long>(); var assetIds = new HashSet<long>();
        var releases = ImmutableArray.CreateBuilder<HostUpdateRelease>();
        foreach (var item in root.GetProperty("releases").EnumerateArray())
        {
            var version = item.GetProperty("hostVersion").GetString()!;
            var minimum = item.GetProperty("minReaderVersion").GetString()!;
            var artifact = item.GetProperty("artifact"); var url = artifact.GetProperty("url").GetString()!;
            var releaseId = item.GetProperty("releaseId").GetInt64(); var assetId = item.GetProperty("assetId").GetInt64();
            if (!versions.Add(version) || !artifacts.Add(url) || !Version.TryParse(minimum.Split('-')[0], out _) ||
                !releaseIds.Add(releaseId) || !assetIds.Add(assetId) ||
                channel == HostUpdateChannel.Stable && version.Contains('-')) throw Invalid();
            var store = item.GetProperty("storeBinding");
            var binding = new UpdateStoreBinding(store.GetProperty("channel").GetString() switch
                { "stable" => ExtensionStoreChannel.Stable, "develop" => ExtensionStoreChannel.Develop, _ => throw Invalid() },
                store.GetProperty("generationId").GetGuid(), store.GetProperty("sequence").GetInt64(),
                store.GetProperty("catalogUrl").GetString()!, store.GetProperty("catalogSha256").GetString()!,
                store.GetProperty("signatureUrl").GetString()!);
            var published = DateTimeOffset.Parse(item.GetProperty("publishedAt").GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.None);
            if (published.Offset != TimeSpan.Zero) throw Invalid();
            releases.Add(new(version, minimum, new(url, artifact.GetProperty("sizeBytes").GetInt64(),
                artifact.GetProperty("sha256").GetString()!), item.GetProperty("payloadManifestSha256").GetString()!, published, binding, releaseId, assetId));
        }
        return new(identity, releases.ToImmutable());
    }

    private static string Wire(HostUpdateChannel value) => value switch
    { HostUpdateChannel.Stable => "stable", HostUpdateChannel.Prerelease => "prerelease", _ => throw Invalid() };
    private static IOException Invalid() => new("update_feed_shape_invalid");
}
