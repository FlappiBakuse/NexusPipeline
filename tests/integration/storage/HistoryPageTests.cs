using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

public sealed class HistoryPageTests
{
    [Fact]
    public void PagesOnlyEligibleRunsInCursorOrder()
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using (var schema = DatabaseConnections.Command(db, null, DatabaseSchema.Sql)) schema.ExecuteNonQuery();
        var ids = Enumerable.Range(1, 68).Select(i => Guid.Parse($"00000000-0000-0000-0000-{i:D12}")).ToArray();
        using (var tx = db.BeginTransaction())
        {
            foreach (var id in ids.Reverse())
            {
                DatabaseConnections.Execute(db, tx, """
                    INSERT INTO operations(operation_id,subject_id,request_digest,operation_kind,status,created_at,
                        execution_run_id,execution_attempt_ordinal,execution_request_json)
                    VALUES($0,'local',$1,'execution.start','completed',$2,$0,1,'{}');
                    """, id, new string('a', 64), id == ids[13] ? "2026-02-01" : "2026-01-01");
                DatabaseConnections.Execute(db, tx, """
                    INSERT INTO run_records VALUES($0,$0,NULL,1,1,$0,1,1,1,2,0,'ok',0,0,$1);
                    """, id, id == ids[2] ? 2 : null);
            }
            tx.Commit();
        }
        var cutoff = new DateTimeOffset(2026, 2, 1, 0, 0, 0, TimeSpan.Zero);
        var page = new Queue<Guid>();
        var seen = new List<Guid>();
        foreach (var expected in new[] { 32, 32, 2, 0 })
        {
            RecordHistoryRetention.ReadPage(db, seen.Count == 0 ? null : seen[^1], cutoff, page);
            Assert.Equal(expected, page.Count);
            seen.AddRange(page);
            page.Clear();
        }
        Assert.Equal(ids.Where(id => id != ids[2] && id != ids[13]), seen);
    }
}
