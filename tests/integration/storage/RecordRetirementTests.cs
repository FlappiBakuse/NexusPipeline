using System.Runtime.Versioning;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class RecordRetirementTests
{
    [Fact]
    public async Task RetiresStoppedContent()
    {
        using var fixture = await RecordRetirementFixture.CreateAsync();
        var source = fixture.Source;
        var run = fixture.Receipt.Facts.RunId;
        var original = new OperationStateStore(source.Instance, new()).Read(fixture.Receipt.JournalId).Export();
        var before = fixture.Items.ToArray();
        Assert.NotEmpty(before);
        using (var held = fixture.Logs.OpenOriginal(before[0].Key, before[0].SnapshotSha256))
        {
            var error = Assert.Throws<IOException>(() => fixture.Retirement.RetireLogsPage(Guid.NewGuid(), "fixture", run, "", 128));
            Assert.Equal("record_retirement_media_in_use", error.Message);
        }

        Assert.Null(fixture.Retirement.RetireLogsPage(Guid.NewGuid(), "fixture", run, "", 128));
        var after = fixture.Items.ToArray();
        Assert.Equal(before.Select(item => item with { ContentAvailability = RecordContentAvailability.Retired }), after);
        Assert.Throws<RetiredContentException>(() => fixture.Logs.OpenOriginal(after[0].Key, after[0].SnapshotSha256));
        fixture.RequireOriginalMetadata(original);

        source.Lease.Dispose();
        using var reopened = InstanceLease.Acquire(source.Instance, new());
        var database = NexusStateDatabase.OpenExisting(source.Instance, Path.Combine(source.Root, "retirement-reopen"),
            new JournalStartupAdmission(source.Instance, new(), null, null, null), null);
        var saved = new LogCatalogReader(source.Instance, database).ReadPage(new(run, fixture.Receipt.Facts.AttemptId, -1, 50));
        Assert.Equal(after, saved.Items.ToArray());
    }
}
