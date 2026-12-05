using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Records;

namespace NexusPipeline.StorageTests;

public sealed class DatabaseSnapshotTests
{
    [Fact(DisplayName = "A Returned History Page Releases Its Snapshot Before The Next Atomic Save")]
    public void ReleasesReadSnapshots()
    {
        var (database, records) = RecordStoreFixture.NewStore();
        var automation = Guid.NewGuid();
        var original = RecordStoreFixture.Record(0, automation);
        records.AppendCompleted([original]);
        var first = records.ReadPage(new(50, automation, default, default, null, default, default, default, global::NexusPipeline.Core.Records.RecordScope.All));
        Assert.Equal(original, Assert.Single(first.Items));
        var added = Enumerable.Range(1, 200).Select(number => RecordStoreFixture.Record(number, automation) with
            { EndedAt = original.EndedAt.AddSeconds(number) }).ToArray();
        records.AppendCompleted(added);
        var query = new RecordQuery(50, automation, default, default, null, default, default, default, global::NexusPipeline.Core.Records.RecordScope.All);
        var expected = added.Prepend(original).Take(query.Limit).ToArray();
        var reopened = new RunRecordStore(database);
        var page = reopened.ReadPage(query);
        Assert.Equal(expected, page.Items);
        Assert.Equal(new RecordCursor(expected[^1].EndedAt, expected[^1].FinalAttempt.RunId), page.Next);
        Assert.Equal(original, Assert.Single(first.Items));
        Assert.Equal(added[^1], Assert.Single(reopened.ReadPage(query with { EndedFromInclusive = added[^1].EndedAt }).Items));
    }

    [Fact(DisplayName = "An Open WAL Read Snapshot Allows Concurrent Publication And Keeps Its Original View")]
    public void PreservesPinnedSnapshot()
    {
        var (database, records) = RecordStoreFixture.NewStore();
        var automation = Guid.NewGuid();
        var original = RecordStoreFixture.Record(0, automation);
        var added = RecordStoreFixture.Record(1, automation);
        records.AppendCompleted([original]);
        using (var reading = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
        using (var snapshot = reading.BeginTransaction(deferred: true))
        {
            using var query = reading.CreateCommand(); query.Transaction = snapshot;
            query.CommandText = "SELECT count(*) FROM main.run_records;";
            Assert.Equal(1L, query.ExecuteScalar());
            records.AppendCompleted([added]);
            Assert.Equal(1L, query.ExecuteScalar());
            snapshot.Commit();
        }
        Assert.Equal(new[] { original, added }, records.ReadPage(new(50, automation, default, default, null, default, default, default, global::NexusPipeline.Core.Records.RecordScope.All)).Items);
    }
}
