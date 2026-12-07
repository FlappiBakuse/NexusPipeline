using System.Collections.Concurrent;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Tests.Fixtures;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class FeedStoreTests
{
    [Fact(DisplayName = "Signed Mixed Reader Feed Is Cached And Preparing A Future Hop Stops Before Download")]
    public async Task AcceptsSteppingStoneFeed()
    {
        using var owner = new ExtensionCatalogFixture();
        using var input = new UpdateFeedFixture();
        var document = input.Document(version: "0.19.0");
        var later = input.Document(version: "0.20.0")["releases"]![0]!.AsObject();
        later["minReaderVersion"] = "0.19.0";
        later["releaseId"] = 3;
        later["assetId"] = 4;
        ((JsonArray)document["releases"]!).Add(later.DeepClone());
        var signed = input.Signed(document);
        var verifier = input.Verifier();
        var store = new UpdateFeedStore(owner.Instance, owner.Database, owner.Lease, owner.Resources, owner.Contracts, verifier);
        var accepted = store.Accept(Guid.NewGuid(), "fixture", verifier.Verify(signed.Feed, signed.Signature, HostUpdateChannel.Stable));
        var cached = store.ReadCached(HostUpdateChannel.Stable)!.Feed;
        Assert.Equal(accepted.Feed.Identity, cached.Identity);
        Assert.Equal(new[] { "0.19.0", "0.20.0" }, cached.Releases.Select(item => item.HostVersion));
        Assert.Equal("0.19.0", AutomaticUpdatePolicy.LatestReachableRelease(cached, "0.18.0")?.HostVersion);

        var trust = new UpdateReleaseTrust(new Dictionary<string, byte[]> { ["fixture-only"] = input.Signer.ExportSubjectPublicKeyInfo() },
            UpdateFeedFixture.FeedRoot, UpdateFeedFixture.StoreRoot, [UpdateFeedFixture.Artifacts], 1, 1);
        await using var updates = new HostUpdateService(owner.Instance, owner.Database, owner.Lease, owner.Resources, owner.Contracts,
            new PayloadApplyRoots(Path.GetDirectoryName(owner.Instance.RuntimeRoot)!, Path.Combine(owner.Instance.RuntimeRoot, "extensions")),
            trust, () => throw new InvalidOperationException("Unexpected update download"), null);
        var operation = new HostUpdateRequest(Guid.NewGuid(), "fixture", cached.Identity, "0.20.0", HostUpdateTiming.Now,
            new(UpdateWindowMode.Headless, false, "/"));
        var rejected = await Assert.ThrowsAsync<IOException>(() => updates.PrepareAsync(operation, default, null));
        Assert.Equal("update_feed_cache_unavailable", rejected.Message);
        Assert.Equal(1, owner.Count("operations"));
    }

    [Fact(DisplayName = "Host Feed Watermarks And Catalog Watermarks Stay Independent Across The Actual Database Reopen")]
    public void SeparatesWatermarkDomains()
    {
        using var owner = new ExtensionCatalogFixture(); using var input = new UpdateFeedFixture();
        var verifier = input.Verifier();
        var store = new UpdateFeedStore(owner.Instance, owner.Database, owner.Lease, owner.Resources, owner.Contracts, verifier);
        var catalog = owner.Verify(owner.Signed(400)); owner.Store.Accept(Guid.NewGuid(), "local", catalog);
        var firstBytes = input.Signed(input.Document(2));
        var first = verifier.Verify(firstBytes.Feed, firstBytes.Signature, HostUpdateChannel.Stable);
        store.Accept(Guid.NewGuid(), "local", first);
        var nextBytes = input.Signed(input.Document(3));
        var next = verifier.Verify(nextBytes.Feed, nextBytes.Signature, HostUpdateChannel.Stable);
        store.Accept(Guid.NewGuid(), "local", next);
        var betaBytes = input.Signed(input.Document(1, "prerelease", "0.18.0-beta.1"));
        var beta = verifier.Verify(betaBytes.Feed, betaBytes.Signature, HostUpdateChannel.Prerelease);
        store.Accept(Guid.NewGuid(), "local", beta);
        Assert.Throws<InvalidOperationException>(() => store.Accept(Guid.NewGuid(), "local", first));
        Assert.Equal(catalog.Identity, owner.Store.ReadCached(ExtensionStoreChannel.Stable)!.Identity);
        var reopened = NexusStateDatabase.OpenExisting(owner.Instance, Path.Combine(owner.Instance.RuntimeRoot, "update-reopen-diagnostic"), null, null);
        var cold = new UpdateFeedStore(owner.Instance, reopened, owner.Lease, owner.Resources, owner.Contracts, verifier);
        Assert.Equal(next.Feed.Identity, cold.ReadCached(HostUpdateChannel.Stable)!.Feed.Identity);
        Assert.Equal(beta.Feed.Identity, cold.ReadCached(HostUpdateChannel.Prerelease)!.Feed.Identity);
        var replacementBytes = input.Signed(input.Document(3));
        var replacement = verifier.Verify(replacementBytes.Feed, replacementBytes.Signature, HostUpdateChannel.Stable);
        Assert.Throws<InvalidOperationException>(() => cold.Accept(Guid.NewGuid(), "local", replacement));
        Assert.Equal(next.Feed.Identity, cold.ReadCached(HostUpdateChannel.Stable)!.Feed.Identity);
    }

    [Fact(DisplayName = "Actual Feed Sql Rollback Keeps The Operation And Watermark Atomic And Allows Only The Original Retry")]
    public void RevertsFeedFailure()
    {
        using var owner = new ExtensionCatalogFixture(); using var input = new UpdateFeedFixture();
        var verifier = input.Verifier();
        var store = new UpdateFeedStore(owner.Instance, owner.Database, owner.Lease, owner.Resources, owner.Contracts, verifier);
        var bytes = input.Signed(input.Document());
        var verified = verifier.Verify(bytes.Feed, bytes.Signature, HostUpdateChannel.Stable); var operation = Guid.NewGuid();
        owner.Sql("CREATE TRIGGER main.stop_feed_acceptance BEFORE INSERT ON trusted_update_feeds BEGIN SELECT RAISE(ABORT,'controlled'); END;");
        Assert.Throws<SqliteException>(() => store.Accept(operation, "local", verified));
        owner.Sql("DROP TRIGGER main.stop_feed_acceptance;");
        Assert.Equal(0, owner.Count("operations")); Assert.Null(store.ReadCached(HostUpdateChannel.Stable));
        store.Accept(operation, "local", verified); store.Accept(operation, "local", verified);
        Assert.Equal(1, owner.Count("operations"));
        Assert.Equal(verified.Feed.Identity, store.ReadCached(HostUpdateChannel.Stable)!.Feed.Identity);
    }
    [Fact(DisplayName = "A Custom Metadata Root Is Actually Requested Without Changing The Signature Or Artifact Trust")]
    public async Task BindsCustomMetadata()
    {
        using var input = new UpdateFeedFixture(); var signed = input.Signed(input.Document());
        var trust = new UpdateTrustPolicy(new Dictionary<string, byte[]> { ["fixture-only"] = input.Signer.ExportSubjectPublicKeyInfo() },
            UpdateFeedFixture.FeedRoot, UpdateFeedFixture.StoreRoot, [UpdateFeedFixture.Artifacts], 1, 1, "0.18.0", "production");
        var handler = new MirrorHandler(signed.Feed, signed.Signature);
        var transport = new UpdateHttpTransport(trust, () => new HttpClient(handler, disposeHandler: false));
        var result = await transport.Feed(HostUpdateChannel.Stable, input.Verifier(), default, "https://mirror.example.test/metadata/update/1/");
        Assert.Equal(1, result.Feed.Identity.Sequence);
        Assert.Equal("fixture-only", result.KeyId);
        Assert.Equal(signed.Feed, result.FeedBytes());
        Assert.Equal(signed.Signature, result.SignatureBytes());
        var expectedRequests = new[] { "https://mirror.example.test/metadata/update/1/stable/feed.json",
            "https://mirror.example.test/metadata/update/1/stable/feed.sig.json" };
        Assert.Equal(expectedRequests, handler.Requests.Order(StringComparer.Ordinal));
        Assert.Equal("update_trust_unavailable",
            Assert.Throws<IOException>(() => trust.RequireArtifact("https://mirror.example.test/arbitrary/Host.zip")).Message);
        var rejection = await Assert.ThrowsAsync<IOException>(() =>
            transport.Feed(HostUpdateChannel.Stable, input.Verifier(), default, "https://127.0.0.1/metadata/"));
        Assert.Equal("update_trust_unavailable", rejection.Message);
        Assert.Equal(expectedRequests, handler.Requests.Order(StringComparer.Ordinal));
    }

    private sealed class MirrorHandler(byte[] feed, byte[] signature) : HttpMessageHandler
    {
        internal ConcurrentQueue<string> Requests { get; } = new();
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Enqueue(request.RequestUri!.AbsoluteUri);
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { RequestMessage = request,
                Content = new ByteArrayContent(request.RequestUri.AbsolutePath.EndsWith("feed.sig.json", StringComparison.Ordinal) ? signature : feed) });
        }
    }

}
