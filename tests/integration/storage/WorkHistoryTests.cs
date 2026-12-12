using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

public sealed class WorkHistoryTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void PreservesOldPendingWorkAndRanksEachKind(int recent)
    {
        using var db = new SqliteConnection("Data Source=:memory:");
        db.Open();
        using (var schema = DatabaseConnections.Command(db, null, DatabaseSchema.Sql)) schema.ExecuteNonQuery();
        using var tx = db.BeginTransaction();
        var owner = Guid.NewGuid();
        for (var i = 0; i < 11; i++)
        {
            var id = Guid.NewGuid();
            DatabaseConnections.Execute(db, tx, """
                INSERT INTO operations(operation_id,subject_id,request_digest,operation_kind,status,created_at)
                VALUES($0,'local',$1,'work',$2,'2026-01-01');
                """, id, new string('a', 64), i < 2 ? "accepted" : "completed");
            DatabaseConnections.Execute(db, tx, """
                INSERT INTO plugin_work_runs(run_key,operation_id,kind,extension_id,provider_id,owner_task_id,result_json,payload_json)
                VALUES($0,$0,$1,'plugin','provider',$2,$3,$4);
                """, id, i % 2 == 0 ? "manual" : "scheduled", i == 10 ? Guid.NewGuid() : owner,
                i < 2 ? null : "{}", i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        using var command = DatabaseConnections.Command(db, tx, PluginWorkRuns.TaskRunQuery, "plugin", "provider", owner.ToString("D"), recent);
        using var rows = command.ExecuteReader();
        var actual = new List<string>();
        while (rows.Read()) actual.Add(rows.GetString(0));
        Assert.Equal(recent == 0 ? new[] { "8", "6", "4", "2", "0", "9", "7", "5", "3", "1" }
            : new[] { "8", "6", "0", "9", "7", "1" }, actual);
    }
}
