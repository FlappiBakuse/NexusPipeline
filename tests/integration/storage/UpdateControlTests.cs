using System.Runtime.Versioning;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Tests.Fixtures;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class UpdateControlTests
{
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
}
