using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using System.Net;
using NexusPipeline.Platform.Extensions;

namespace NexusPipeline.Platform.Maintenance;

internal sealed class UpdateFeedStore
{
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly InstanceLease _lease;
    private readonly ResourceLeaseManager _resources;
    private readonly UpdateFeedVerifier _verifier;
    private readonly RuntimePayloadStore _blobs;
    private static readonly ResourceClaim[] WriteClaims = [new("maintenance:feed", ResourceClaimMode.Mutation), new("runtime:payloads", ResourceClaimMode.Reference)];
    internal static readonly ResourceClaim[] ReadClaims = [new("maintenance:feed", ResourceClaimMode.Reference), new("runtime:payloads", ResourceClaimMode.Reference)];

    internal UpdateFeedStore(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ResourceLeaseManager resources, ContractReader contracts, UpdateFeedVerifier verifier)
    {
        lease.VerifyHeld(instance);
        if (database.InstanceId != instance.InstanceId || !StringComparer.OrdinalIgnoreCase.Equals(database.RuntimeRoot, instance.RuntimeRoot)) throw Invalid();
        _instance = instance; _database = database; _lease = lease; _resources = resources; _verifier = verifier; _blobs = new(instance, contracts);
    }

    internal VerifiedUpdateFeed Accept(Guid operationId, string subject, VerifiedUpdateFeed input)
    {
        _lease.VerifyHeld(_instance);
        var verified = _verifier.Verify(input.FeedBytes(), input.SignatureBytes(), input.Feed.Identity.Channel);
        using var root = _resources.TryAcquire(operationId, WriteClaims).Lease ?? throw Invalid();
        using var borrow = root.Borrow(_resources, operationId, WriteClaims);
        return borrow.Use(() => _lease.PublishExecution(() =>
        {
            var saved = new SavedUpdateFeed(verified.Feed.Identity, verified.KeyId,
                _blobs.PersistPlan(verified.FeedBytes()), _blobs.PersistPlan(verified.SignatureBytes()));
            var identity = new OperationIdentity(operationId, subject, UpdateFeedRows.RequestDigest(saved), "maintenance.feed.accept");
            using var feed = _blobs.OpenVerified(saved.Feed);
            using var signature = _blobs.OpenVerified(saved.Signature);
            _database.Write((connection, transaction) =>
            {
                var prior = OperationRows.ReadExisting(connection, transaction, identity);
                _ = OperationRows.Accept(connection, transaction, identity, DateTimeOffset.UtcNow);
                using var command = connection.CreateCommand(); command.Transaction = transaction;
                command.CommandText = "UPDATE main.operations SET status='completed' WHERE operation_id=$operation;";
                command.Parameters.AddWithValue("$operation", operationId.ToString("D"));
                if (command.ExecuteNonQuery() != 1 || prior is { Status: not "completed" }) throw Invalid();
                UpdateFeedRows.Accept(connection, transaction, saved, _verifier.Floor(saved.Identity.Channel), operationId);
                return true;
            }, false);
            return verified;
        }));
    }

    internal VerifiedUpdateFeed? ReadCached(HostUpdateChannel channel)
    {
        _lease.VerifyHeld(_instance);
        using var root = _resources.TryAcquire(Guid.NewGuid(), ReadClaims).Lease ?? throw Invalid();
        return ReadHead(_database, _blobs, _verifier, channel);
    }

    internal (HostUpdateRelease Release, HostUpdateFeed Feed) RequireRelease(ResourceOperationLease root,
        UpdateFeedIdentity expected, string version)
    {
        _lease.VerifyHeld(_instance);
        using var borrow = root.Borrow(_resources, root.OperationId, ReadClaims);
        return borrow.Use(() => RequireRelease(_database, _blobs, _verifier, expected, version));
    }

    internal static HostUpdateRelease RequireCurrent(RuntimeInstance instance, NexusStateDatabase database,
        ContractReader contracts, UpdateFeedVerifier verifier, UpdateFeedIdentity expected, string version) =>
        RequireRelease(database, new(instance, contracts), verifier, expected, version).Release;

    private static (HostUpdateRelease Release, HostUpdateFeed Feed) RequireRelease(NexusStateDatabase database, RuntimePayloadStore blobs,
        UpdateFeedVerifier verifier, UpdateFeedIdentity expected, string version)
    {
        var feed = ReadHead(database, blobs, verifier, expected.Channel)?.Feed ?? throw Invalid();
        if (feed.Identity != expected) throw Invalid();
        return (feed.Releases.SingleOrDefault(release => release.HostVersion == version && verifier.CanRead(release)) ?? throw Invalid(), feed);
    }

    private static VerifiedUpdateFeed? ReadHead(NexusStateDatabase database, RuntimePayloadStore blobs,
        UpdateFeedVerifier verifier, HostUpdateChannel channel)
    {
        using var connection = database.Open();
        using var transaction = DatabaseConnections.BeginRead(connection);
        var saved = UpdateFeedRows.ReadHead(connection, transaction, channel);
        if (saved is null) return null;
        byte[] Read(BlobReference reference)
        {
            using var input = blobs.OpenVerified(reference);
            var bytes = new byte[checked((int)input.Length)];
            input.ReadExactly(bytes);
            return bytes;
        }
        var feed = verifier.Verify(Read(saved.Feed), Read(saved.Signature), channel);
        if (feed.Feed.Identity != saved.Identity || feed.KeyId != saved.KeyId) throw Invalid();
        return feed;
    }

    private static IOException Invalid() => new("update_feed_cache_unavailable");
}

internal sealed record SavedUpdateFeed(UpdateFeedIdentity Identity, string KeyId, BlobReference Feed, BlobReference Signature);

internal static class UpdateFeedRows
{
    internal static SavedUpdateFeed? ReadHead(SqliteConnection connection, SqliteTransaction transaction, HostUpdateChannel channel)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT f.sequence,f.feed_sha256,f.key_id,f.feed_size,f.signature_sha256,f.signature_size," +
            "o.request_digest,o.operation_kind,o.status FROM main.trusted_update_feeds f " +
            "LEFT JOIN main.operations o ON o.operation_id=f.first_operation_id WHERE f.format='nexus.update.feed' AND f.channel=$channel " +
            "ORDER BY f.sequence DESC LIMIT 1;";
        command.Parameters.AddWithValue("$channel", Channel(channel));
        using var row = command.ExecuteReader();
        return row.Read() ? Read(row, channel) : null;
    }

    internal static void Accept(SqliteConnection connection, SqliteTransaction transaction, SavedUpdateFeed proposed, long floor, Guid operationId)
    {
        var current = ReadHead(connection, transaction, proposed.Identity.Channel);
        UpdateFeedPolicy.Require(proposed.Identity, floor, current?.Identity);
        if (current?.Identity.Sequence == proposed.Identity.Sequence)
        {
            if (current != proposed) throw Invalid();
            return;
        }
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO main.trusted_update_feeds(format,channel,sequence,feed_sha256,key_id,feed_size," +
            "signature_sha256,signature_size,first_operation_id) VALUES('nexus.update.feed',$channel,$seq,$sha,$key,$size,$sig,$sigsize,$operation);";
        command.Parameters.AddWithValue("$channel", Channel(proposed.Identity.Channel));
        command.Parameters.AddWithValue("$seq", proposed.Identity.Sequence);
        command.Parameters.AddWithValue("$sha", proposed.Feed.Sha256);
        command.Parameters.AddWithValue("$key", proposed.KeyId);
        command.Parameters.AddWithValue("$size", proposed.Feed.SizeBytes);
        command.Parameters.AddWithValue("$sig", proposed.Signature.Sha256);
        command.Parameters.AddWithValue("$sigsize", proposed.Signature.SizeBytes);
        command.Parameters.AddWithValue("$operation", operationId.ToString("D"));
        command.ExecuteNonQuery();
    }

    private static SavedUpdateFeed Read(SqliteDataReader row, HostUpdateChannel channel)
    {
        if (row.IsDBNull(0)) throw Invalid();
        var identity = new UpdateFeedIdentity(channel, row.GetInt64(0), row.GetString(1));
        UpdateFeedPolicy.Require(identity, 1, null);
        var result = new SavedUpdateFeed(identity, row.GetString(2), Plan(identity.Sha256, row.GetInt64(3)),
            Plan(row.GetString(4), row.GetInt64(5)));
        if (row.IsDBNull(6) || row.GetString(6) != RequestDigest(result) || row.GetString(7) != "maintenance.feed.accept" ||
            row.GetString(8) != "completed") throw Invalid();
        return result;
    }

    private static BlobReference Plan(string sha, long size)
    {
        if (sha is not { Length: 64 } || sha.Any(c => c is not (>= 'a' and <= 'f' or >= '0' and <= '9')) ||
            size is < 1 or > 2097152) throw Invalid();
        return new($"blobs/plans/{sha}.json", size, sha);
    }

    internal static string RequestDigest(SavedUpdateFeed value) => Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes(Channel(value.Identity.Channel) + "\n" + value.Feed.Sha256 + "\n" + value.Signature.Sha256)));
    internal static string Channel(HostUpdateChannel value) => value switch
    { HostUpdateChannel.Stable => "stable", HostUpdateChannel.Prerelease => "prerelease", _ => throw Invalid() };
    private static IOException Invalid() => new("update_feed_cache_unbound");
}

internal sealed class UpdateHttpTransport(UpdateTrustPolicy trust, Func<HttpClient> createClient)
{
    internal async Task<VerifiedUpdateFeed> Feed(HostUpdateChannel channel, UpdateFeedVerifier verifier,
        CancellationToken cancellation, string? sourceRoot)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        using var client = createClient();
        var feed = await Metadata(client, trust.FeedUrl(channel, sourceRoot), timeout.Token);
        var signature = await Metadata(client, trust.SignatureUrl(channel, sourceRoot), timeout.Token);
        return verifier.Verify(feed, signature, channel);
    }

    internal async Task Artifact(HostUpdateArtifact artifact, Stream destination, CancellationToken cancellation,
        Action<long, long>? received)
    {
        trust.RequireArtifact(artifact.Url);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        using var client = createClient();
        var current = new Uri(artifact.Url);
        for (var hop = 0; ; hop++)
        {
            trust.RequireArtifact(current.AbsoluteUri);
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            RequireFinalRequest(response, current);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or HttpStatusCode.SeeOther or
                HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (hop == 3 || response.Headers.Location is not { } next) throw Invalid();
                current = next.IsAbsoluteUri ? next : new(current, next);
                continue;
            }
            await StoreResponseReader.Artifact(response, destination, artifact.SizeBytes, artifact.Sha256,
                timeout.Token, maximumBytes: 1073741824,
                received: received is null ? null : bytes => received(bytes, artifact.SizeBytes));
            return;
        }
    }

    private static async Task<byte[]> Metadata(HttpClient client, Uri address, CancellationToken cancellation)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address);
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation);
        RequireFinalRequest(response, address);
        return await StoreResponseReader.Metadata(response, cancellation);
    }

    private static void RequireFinalRequest(HttpResponseMessage response, Uri expected)
    {
        if (response.RequestMessage?.RequestUri?.AbsoluteUri != expected.AbsoluteUri) throw Invalid();
    }
    private static IOException Invalid() => new("maintenance_download_invalid");
}
