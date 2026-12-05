using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Scheduling;

internal static class ManualWorkInventory
{
    internal static void VerifyStopped(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
    {
        Visit(instance, database, contracts, state =>
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            if (state.Result is null && Processes.WriterStopEvidence.ObserveProcess(state.Source.Document.Creator.Process) != Core.Execution.WriterState.Stopped)
                throw new IOException("manual_work_owner_unconfirmed");
        });
    }

    internal static void Visit(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, Action<ManualWorkState> visit)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        Visit(instance, contracts, connection, transaction, visit);
        transaction.Commit();
    }

    internal static void Visit(RuntimeInstance instance, ContractReader contracts, SqliteConnection connection,
        SqliteTransaction transaction, Action<ManualWorkState> visit)
    {
        var after = "";
        var pendingCount = 0;
        while (true)
        {
            using var command = DatabaseConnections.Command(connection, transaction,
                "SELECT operation_id,relative_path,size_bytes,sha256 FROM main.manual_work_runs WHERE operation_id>$0 ORDER BY operation_id LIMIT 200;", after);
            var page = new List<(string Id, BlobReference Reference)>();
            using (var rows = command.ExecuteReader())
                while (rows.Read()) page.Add((rows.GetString(0), new(rows.GetString(1), rows.GetInt64(2), rows.GetString(3))));
            if (page.Count == 0) break;
            foreach (var item in page)
            {
                var state = ManualWorkRows.Read(instance, contracts, connection, transaction, item.Reference);
                if (state.Source.Document.OperationId.ToString("D") != item.Id) throw ManualWorkCodec.Invalid();
                if (state.Result is null && ++pendingCount > 4096) throw ManualWorkCodec.Invalid();
                visit(state);
            }
            after = page[^1].Id;
        }
        using var orphans = DatabaseConnections.Command(connection, transaction,
            "SELECT EXISTS(SELECT 1 FROM main.operations o LEFT JOIN main.manual_work_runs m ON m.operation_id=o.operation_id WHERE o.operation_kind='manual.work-run' AND m.operation_id IS NULL) " +
            "OR EXISTS(SELECT 1 FROM main.manual_work_begin b LEFT JOIN main.manual_work_runs m ON m.operation_id=b.operation_id WHERE m.operation_id IS NULL) " +
            "OR EXISTS(SELECT 1 FROM main.manual_work_result r LEFT JOIN main.manual_work_runs m ON m.operation_id=r.operation_id WHERE m.operation_id IS NULL);");
        if ((long)orphans.ExecuteScalar()! != 0) throw ManualWorkCodec.Invalid();
    }
}
