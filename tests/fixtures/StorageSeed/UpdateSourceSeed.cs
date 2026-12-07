using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Installation;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
internal static class UpdateSourceSeed
{
    private const string FixtureKey = "MIGHAgEAMBMGByqGSM49AgEGCCqGSM49AwEHBG0wawIBAQQgWpZv4Vh8uPyfZ4ZZezQcI9hlF9tOwjVOs9kjl7OTziahRANCAATq7KMElrKXPlb7Tx9gEcy6kPu+eMQ6w04VAaUuSyNYx340Arzn7SuseSDzOi5ubrg82NS+sxXsk6FApFVR1YMG";
    private static readonly Guid Generation = Guid.Parse("23000000-0000-4000-8000-000000000001");

    internal sealed record SignedSource(UpdateFeedIdentity Identity, string HostVersion, byte[] Feed, byte[] Signature, byte[] Archive);

    internal static SignedSource Register(RuntimeInstance instance, NexusStateDatabase database, string zipPath, byte[] manifest,
        object binding, string hostVersion, string profile = "test")
    {
        var contracts = new ContractReader(); var blobs = new RuntimePayloadStore(instance, contracts);
        var zipBytes = File.ReadAllBytes(zipPath);
        var feed = JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "nexus.update.feed", version = 1, channel = "stable", sequence = 1,
            releases = new[] { new { hostVersion, minReaderVersion = "0.18.0", releaseId = 1, assetId = 2,
                artifact = new { url = $"https://assets.example.test/releases/download/host/{hostVersion}/Host.zip", sizeBytes = zipBytes.Length, sha256 = Digest(zipBytes) },
                payloadManifestSha256 = Digest(manifest), publishedAt = "2026-10-22T00:00:00.0000000Z", storeBinding = binding } }
        });
        using var signer = CreateSigner();
        var signature = JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "nexus.detached.signature", version = 1, keyId = "fixture-only", algorithm = "ecdsa-p256-sha256", encoding = "base64-p1363",
            signature = Convert.ToBase64String(signer.SignData(feed, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
        });
        var verifier = Verifier(contracts, profile);
        var accepted = verifier.Verify(feed, signature, HostUpdateChannel.Stable);
        var saved = new SavedUpdateFeed(accepted.Feed.Identity, accepted.KeyId, blobs.PersistPlan(feed), blobs.PersistPlan(signature));
        var identity = new OperationIdentity(Guid.NewGuid(), "fixture-update-feed", UpdateFeedRows.RequestDigest(saved), "maintenance.feed.accept");
        database.Write((connection, transaction) =>
        {
            OperationRows.Accept(connection, transaction, identity, DateTimeOffset.UtcNow);
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "UPDATE main.operations SET status='completed' WHERE operation_id=$operation;";
            command.Parameters.AddWithValue("$operation", identity.OperationId.ToString("D"));
            if (command.ExecuteNonQuery() != 1) throw new IOException("fixture_feed_acceptance_failed");
            UpdateFeedRows.Accept(connection, transaction, saved, 1, identity.OperationId); return true;
        }, false);
        return new(accepted.Feed.Identity, hostVersion, feed, signature, zipBytes);
    }

    internal static object StoreBinding() => new { channel = "stable", generationId = Generation, sequence = 1,
        catalogUrl = $"https://store.example.test/metadata/store/1/stable/generations/{Generation:D}/catalog.json",
        catalogSha256 = new string('c', 64),
        signatureUrl = $"https://store.example.test/metadata/store/1/stable/generations/{Generation:D}/catalog.sig.json" };
    internal static UpdateFeedVerifier Verifier(ContractReader contracts, string profile = "production")
    {
        using var signer = CreateSigner();
        return new(contracts, new(new Dictionary<string, byte[]> { ["fixture-only"] = signer.ExportSubjectPublicKeyInfo() },
            new("https://updates.example.test/metadata/update/1/"), new("https://store.example.test/metadata/store/1/"),
            [new("https://assets.example.test/releases/download/")], 1, 1, "0.18.0", profile));
    }
    internal static CatalogSigningKey CreateSigner()
    {
        var bytes = Convert.FromBase64String(FixtureKey);
        try { return new(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
    private static string Digest(byte[] value) => Convert.ToHexStringLower(SHA256.HashData(value));
}
