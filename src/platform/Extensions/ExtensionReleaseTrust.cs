using NexusPipeline.Platform.Maintenance;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using static NexusPipeline.Platform.Serialization.ControlRequestJson;

namespace NexusPipeline.Platform.Extensions;

public sealed class ExtensionReleaseTrust
{
    internal StoreTrustPolicy Policy { get; }

    internal static ExtensionReleaseTrust? Configured()
    {
#if NEXUS_TEST_HOST
        return ExtensionTestTrust.Create();
#else
        return Security.ReleaseTrustConfiguration.Current?.Extensions;
#endif
    }

    public ExtensionReleaseTrust(IReadOnlyDictionary<string, byte[]> publicKeys, Uri metadataRoot,
        IReadOnlyList<Uri> artifactRoots, long stableFloor, long developFloor)
    {
        Policy = new(publicKeys, metadataRoot, artifactRoots, stableFloor, developFloor, UpdateReleaseTrust.CurrentVersion, "0.1.0");
    }
}

internal sealed class ExtensionCatalogVerifier(ContractReader contracts, StoreTrustPolicy trust)
{
    internal VerifiedExtensionCatalog Verify(ReadOnlyMemory<byte> pointer, ReadOnlyMemory<byte> catalog,
        ReadOnlyMemory<byte> signature, ExtensionStoreChannel expectedChannel, StorePointer? parsedPointer = null)
    {
        try { return VerifiedExtensionCatalog.Verify(this, pointer, catalog, signature, expectedChannel, parsedPointer); }
        catch (Exception error) when (error is JsonException or CryptographicException or FormatException)
        { throw new IOException("extension_catalog_signature_invalid", error); }
    }

    internal T VerifyCore<T>(ReadOnlyMemory<byte> pointer, ReadOnlyMemory<byte> catalog, ReadOnlyMemory<byte> signature,
        ExtensionStoreChannel expectedChannel, Func<ExtensionCatalogIdentity, string, DateTimeOffset,
            ImmutableArray<ExtensionCatalogEntry>, byte[], byte[], byte[], T> accept, StorePointer? parsedPointer)
        => DecodeCore(pointer, catalog, signature, expectedChannel, trust.Floor(expectedChannel), accept, parsedPointer);

    internal void RequireRecorded(ReadOnlyMemory<byte> pointer, ReadOnlyMemory<byte> catalog,
        ReadOnlyMemory<byte> signature, ExtensionCatalogIdentity expected, string keyId, ExtensionCatalogEntry? entry)
    {
        try
        {
            var valid = DecodeCore(pointer, catalog, signature, expected.Channel, 1,
                (identity, actualKey, _, entries, _, _, _) =>
                    identity == expected && actualKey == keyId && (entry is null || entries.Contains(entry)));
            if (!valid) throw Invalid();
        }
        catch (Exception error) when (error is JsonException or CryptographicException or FormatException)
        { throw new IOException("extension_catalog_signature_invalid", error); }
    }

    private T DecodeCore<T>(ReadOnlyMemory<byte> pointer, ReadOnlyMemory<byte> catalog, ReadOnlyMemory<byte> signature,
        ExtensionStoreChannel expectedChannel, long minimumSequence, Func<ExtensionCatalogIdentity, string, DateTimeOffset,
            ImmutableArray<ExtensionCatalogEntry>, byte[], byte[], byte[], T> accept, StorePointer? parsedPointer = null)
    {
        var p = Own(pointer); var c = Own(catalog); var s = Own(signature);
        var hint = parsedPointer ?? ReadPointer(contracts, p);
        var signed = ReadSignature(contracts, s);
        byte[] detached;
        try { detached = Convert.FromBase64String(signed.Signature); }
        catch (FormatException error) { throw new IOException("extension_catalog_signature_invalid", error); }
        if (detached.Length != 64 || Convert.ToBase64String(detached) != signed.Signature) throw Invalid();
        var sha = Convert.ToHexStringLower(SHA256.HashData(c));
        if (sha != hint.CatalogSha256) throw Invalid();
        trust.Verify(signed.KeyId, c, detached);
        var saved = ValidateCatalog(contracts.Read<StoreCatalog>(c), out var published);
        var channel = saved.Channel switch
        { "stable" => ExtensionStoreChannel.Stable, "develop" => ExtensionStoreChannel.Develop, _ => throw Invalid() };
        if (channel != expectedChannel || hint.Channel != saved.Channel || hint.GenerationId != saved.GenerationId ||
            hint.Sequence != saved.Sequence || !Guid.TryParseExact(saved.GenerationId, "D", out var generation) || generation == Guid.Empty)
            throw Invalid();
        trust.RequireCatalogUrls(channel, generation, hint.CatalogUrl, hint.SignatureUrl);
        var identity = new ExtensionCatalogIdentity(channel, generation, saved.Sequence, sha);
        CatalogSequencePolicy.Require(identity, minimumSequence, null);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var artifacts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var entries = ImmutableArray.CreateBuilder<ExtensionCatalogEntry>(saved.Entries.Count);
        foreach (var item in saved.Entries)
        {
            if (!ids.Add(item.ExtensionId) || !artifacts.Add(item.ArtifactName) || item.SdkVersion != trust.SdkVersion ||
                AutomaticUpdatePolicy.CompareVersions(item.MinHostVersion, trust.HostVersion) > 0 ||
                item.Artifact.SizeBytes > 268435456) throw Invalid();
            trust.RequireArtifactUrl(item.Artifact.Url);
            entries.Add(new(item.ExtensionId, item.ArtifactName, item.PackageVersion, item.Kind, item.MinHostVersion,
                item.SdkVersion, item.Artifact.Url, item.Artifact.SizeBytes, item.Artifact.Sha256, item.ManifestSha256)
                { Metadata = ExtensionMetadataReader.Read(item.Metadata) });
        }
        return accept(identity, signed.KeyId, published, entries.ToImmutable(), p, c, s);
    }

    internal static StorePointer ReadPointer(ContractReader reader, ReadOnlyMemory<byte> bytes)
    {
        var hint = reader.Read<StorePointer>(bytes);
        Require(hint.Format == "nexus.store.pointer" && hint.Version == 1 &&
            IsUuid(hint.GenerationId) && Revision(hint.Sequence, 1) && hint.Channel is "stable" or "develop" &&
            Digest(hint.CatalogSha256) && HttpsUrl(hint.CatalogUrl) && HttpsUrl(hint.SignatureUrl));
        return hint;
    }

    internal static DetachedSignature ReadSignature(ContractReader reader, ReadOnlyMemory<byte> bytes)
    {
        var signature = reader.Read<DetachedSignature>(bytes);
        Require(signature.Format == "nexus.detached.signature" && signature.Version == 1 &&
            signature.Algorithm == "ecdsa-p256-sha256" && signature.Encoding == "base64-p1363" &&
            ExtensionManifestAdmission.Matches(signature.KeyId, 80, @"\A[a-z][a-z0-9-]+\z") &&
            ExtensionManifestAdmission.Matches(signature.Signature, 88, @"\A[A-Za-z0-9+/]{86}==\z"));
        return signature;
    }

    internal static StoreCatalog ValidateCatalog(StoreCatalog catalog, out DateTimeOffset published)
    {
        var validDate = StrictJson.ReadUtc(catalog.PublishedAt, out published);
        Require(catalog.Format == "nexus.store.catalog" && catalog.Version == 1 &&
            IsUuid(catalog.GenerationId) && Revision(catalog.Sequence, 1) && catalog.Channel is "stable" or "develop" &&
            validDate && catalog.Entries.Count <= 1000);
        foreach (var entry in catalog.Entries)
            Require(entry is not null && ExtensionId(entry.ExtensionId) && ExtensionManifestAdmission.ArtifactName(entry.ArtifactName) &&
                AutomaticUpdatePolicy.IsValidVersion(entry.PackageVersion) && AutomaticUpdatePolicy.IsValidVersion(entry.MinHostVersion) &&
                entry.Kind is "managed-code" or "data-specialized" && entry.SdkVersion == "0.1.0" &&
                Digest(entry.ManifestSha256) && entry.Artifact.SizeBytes > 0 &&
                Digest(entry.Artifact.Sha256) && HttpsUrl(entry.Artifact.Url));
        return catalog;
    }

    private static bool HttpsUrl(string value) => value.Length <= 2048 &&
        value.StartsWith("https://", StringComparison.Ordinal) &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsWellFormedOriginalString();

    internal long Floor(ExtensionStoreChannel channel) => trust.Floor(channel);
    private static byte[] Own(ReadOnlyMemory<byte> value)
    {
        if (value.Length is < 1 or > StrictJson.MaximumBytes ||
            value.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) throw Invalid();
        return value.ToArray();
    }
    private static IOException Invalid() => new("extension_catalog_signature_invalid");
}

internal sealed class VerifiedExtensionCatalog
{
    private readonly byte[] _pointer, _catalog, _signature;
    internal ExtensionCatalogIdentity Identity { get; }
    internal string KeyId { get; }
    internal DateTimeOffset PublishedAt { get; }
    internal ImmutableArray<ExtensionCatalogEntry> Entries { get; }

    private VerifiedExtensionCatalog(ExtensionCatalogIdentity identity, string keyId, DateTimeOffset publishedAt,
        ImmutableArray<ExtensionCatalogEntry> entries, byte[] pointer, byte[] catalog, byte[] signature)
    {
        Identity = identity; KeyId = keyId; PublishedAt = publishedAt; Entries = entries;
        _pointer = pointer.ToArray(); _catalog = catalog.ToArray(); _signature = signature.ToArray();
    }

    internal static VerifiedExtensionCatalog Verify(ExtensionCatalogVerifier verifier, ReadOnlyMemory<byte> pointer,
        ReadOnlyMemory<byte> catalog, ReadOnlyMemory<byte> signature, ExtensionStoreChannel expectedChannel, StorePointer? parsedPointer) =>
        verifier.VerifyCore<VerifiedExtensionCatalog>(pointer, catalog, signature, expectedChannel,
            (identity, key, date, entries, p, c, s) => new(identity, key, date, entries, p, c, s), parsedPointer);

    internal byte[] PointerBytes() => _pointer.ToArray();
    internal byte[] CatalogBytes() => _catalog.ToArray();
    internal byte[] SignatureBytes() => _signature.ToArray();
}
