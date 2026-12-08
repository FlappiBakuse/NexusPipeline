using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Extensions;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class CatalogStoreTests
{
    [Fact(DisplayName = "Accepted Maximum And Generation Remain Independent For Each Channel Across An Actual Reopen")]
    public void SeparatesChannelFloors()
    {
        using var fixture = new ExtensionCatalogFixture(stableFloor: 5, developFloor: 2);
        var stable = fixture.Verify(fixture.Signed(5));
        var envelope = JsonNode.Parse(stable.SignatureBytes())!.AsObject();
        var signature = Convert.FromBase64String(envelope["signature"]!.GetValue<string>());
        signature[^1] ^= 1;
        envelope["signature"] = Convert.ToBase64String(signature);
        Assert.ThrowsAny<IOException>(() => fixture.Verifier.Verify(stable.PointerBytes(), stable.CatalogBytes(),
            JsonSerializer.SerializeToUtf8Bytes(envelope), ExtensionStoreChannel.Stable));
        var develop = fixture.Verify(fixture.Signed(2, "develop"), ExtensionStoreChannel.Develop);
        fixture.Store.Accept(Guid.NewGuid(), "fixture", stable); fixture.Store.Accept(Guid.NewGuid(), "fixture", develop);
        Assert.Throws<InvalidOperationException>(() => fixture.Verify(fixture.Signed(4)));
        var newer = fixture.Verify(fixture.Signed(6)); fixture.Store.Accept(Guid.NewGuid(), "fixture", newer);
        Assert.Throws<InvalidOperationException>(() => fixture.Store.Accept(Guid.NewGuid(), "fixture", stable));
        Assert.Throws<IOException>(() => fixture.Verifier.Verify(develop.PointerBytes(), develop.CatalogBytes(),
            develop.SignatureBytes(), ExtensionStoreChannel.Stable));
        var reopened = NexusStateDatabase.OpenExisting(fixture.Instance, Path.Combine(fixture.Instance.RuntimeRoot, "diagnostic"), null, null);
        Assert.Equal(fixture.Database.InstanceId, reopened.InstanceId);
        var reopenedStore = new ExtensionCatalogStore(fixture.Instance, reopened, fixture.Lease, fixture.Resources, fixture.Contracts, fixture.Verifier);
        Assert.Equal(newer.Identity, reopenedStore.ReadCached(ExtensionStoreChannel.Stable)!.Identity);
        Assert.Equal(develop.Identity, fixture.Store.ReadCached(ExtensionStoreChannel.Develop)!.Identity);
        Assert.Equal(3, fixture.Count("extension_catalog_acceptances"));
    }

    [Fact(DisplayName = "Same Sequence Cannot Replace The Original Signed Generation And Operation Replay Cannot Change Its Subject")]
    public void BindsSignedGenerations()
    {
        using var fixture = new ExtensionCatalogFixture();
        var original = fixture.Verify(fixture.Signed()); var operation = Guid.NewGuid();
        fixture.Store.Accept(operation, "fixture", original);
        fixture.Store.Accept(operation, "fixture", original);
        Assert.Throws<OperationConflictException>(() => fixture.Store.Accept(operation, "other-subject", original));
        var replacement = fixture.Verify(fixture.Signed());
        Assert.Throws<InvalidOperationException>(() => fixture.Store.Accept(Guid.NewGuid(), "fixture", replacement));
        Assert.Equal(original.Identity, fixture.Store.ReadCached(ExtensionStoreChannel.Stable)!.Identity);
        Assert.Equal(1, fixture.Count("extension_catalog_acceptances")); Assert.Equal(1, fixture.Count("operations"));
    }

}
