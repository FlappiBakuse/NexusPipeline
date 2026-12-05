using System.Runtime.Versioning;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class NotificationProjectionTests(ITestOutputHelper output)
{
    [Theory(DisplayName = "Notification Settlement Rechecks Changed Data Without Connection-Local Triggers")]
    [InlineData(128)]
    [InlineData(2048)]
    [InlineData(12000)]
    public void BoundsSettledHistoryProof(int history)
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        source.Lease.BindDatabase(source.Database);
        var path = source.Database.DatabasePath;
        var last = $"fa7293c7-28de-41ef-b83b-{history:D12}";
        const string orphan = "fa7293c7-28de-41ef-b83b-000000012001";
        using (var writer = DatabaseConnections.Open(path, false, true))
        using (var transaction = writer.BeginTransaction(deferred: false))
        {
            using var seed = DatabaseConnections.Command(writer, transaction, """
                WITH RECURSIVE numbers(n) AS (VALUES(1) UNION ALL SELECT n+1 FROM numbers WHERE n<$0)
                INSERT INTO main.operations(operation_id,subject_id,request_digest,operation_kind,status,created_at)
                SELECT printf('fa7293c7-28de-41ef-b83b-%012d',n),'fixture:notification-history',printf('%064d',n),
                       'notification.delivery','completed','2026-01-01T00:00:00Z' FROM numbers;
                INSERT INTO main.notification_deliveries(operation_id,acceptance_id,task_id,relative_path,size_bytes,sha256,
                    document_json,state,updated_at,terminal_json,receipt_json)
                SELECT operation_id,operation_id,'fa7293c7-28de-41ef-b83c-000000000001','blobs/plans/fixture.json',1,request_digest,
                    X'7B7D','Sent',created_at,'{"state":"succeeded"}','{"state":"succeeded"}'
                FROM main.operations WHERE subject_id='fixture:notification-history';
                INSERT INTO main.operation_deduplication(subject,operation_id,request_digest,receipt_json)
                SELECT subject_id,operation_id,request_digest,'{"state":"succeeded"}'
                FROM main.operations WHERE subject_id='fixture:notification-history';
                """, history);
            seed.ExecuteNonQuery();
            transaction.Commit();
        }
        var queue = new NotificationRuntimeQueue(source.Instance, source.Database, new());
        Assert.True(queue.VerifySettled());
        RequireNoTriggers(readOnly: false);
        RequireNoTriggers(readOnly: true);
        var unchanged = CountInstructions();
        const string update = "UPDATE main.notification_deliveries SET updated_at=$0 WHERE operation_id=$1;";
        Change(update, "2026-01-02T00:00:00Z", last);
        var changed = CountInstructions();
        using (var other = DatabaseConnections.Open(path, allowPooling: false, readOnly: false))
        using (var restore = DatabaseConnections.Command(other, null, update, "2026-01-01T00:00:00Z", last))
            Assert.Equal(1, restore.ExecuteNonQuery());
        var full = CountInstructions();

        Change("""
            INSERT INTO main.operations(operation_id,subject_id,request_digest,operation_kind,status,created_at)
            VALUES($0,'fixture:orphan',printf('%064d',0),'notification.delivery','completed','2026-01-01T00:00:00Z');
            """, orphan);
        Assert.Throws<IOException>(() => queue.VerifySettled());
        Change("DELETE FROM main.operations WHERE operation_id=$0;", orphan);
        Assert.True(queue.VerifySettled());

        using (var other = DatabaseConnections.Open(path, allowPooling: false, readOnly: false))
        using (var remove = DatabaseConnections.Command(other, null,
            "UPDATE main.notification_deliveries SET receipt_json=NULL WHERE operation_id=$0;", last))
            Assert.Equal(1, remove.ExecuteNonQuery());
        Assert.Throws<IOException>(() => queue.VerifySettled());
        output.WriteLine($"settled notification verification: {history} historical deliveries, SQLite progress callbacks at 100 VM instructions" +
            $" full={full}, unchanged={unchanged}, one changed delivery={changed}");
        Assert.InRange(unchanged, 0, 12);
        Assert.True(changed > unchanged);
        Assert.True(full > unchanged);

        void RequireNoTriggers(bool readOnly)
        {
            using var connection = DatabaseConnections.Open(path, readOnly, true);
            using var query = DatabaseConnections.Command(connection, null,
                "SELECT count(*) FROM temp.sqlite_schema WHERE type='trigger';");
            Assert.Equal(0L, query.ExecuteScalar());
        }

        void Change(string sql, params object[] parameters)
        {
            using var writer = DatabaseConnections.Open(path, false, true);
            using var command = DatabaseConnections.Command(writer, null, sql, parameters);
            Assert.Equal(1, command.ExecuteNonQuery());
        }

        int CountInstructions()
        {
            var batches = 0;
            SQLitePCL.sqlite3 handle;
            using (var connection = DatabaseConnections.Open(path, readOnly: true, allowPooling: true)) handle = connection.Handle!;
            SQLitePCL.raw.sqlite3_progress_handler(handle, 100, _ => { batches++; return 0; }, null);
            try { Assert.True(queue.VerifySettled()); }
            finally { SQLitePCL.raw.sqlite3_progress_handler(handle, 0, null, null); }
            return batches;
        }
    }
}
