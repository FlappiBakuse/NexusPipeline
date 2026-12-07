using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Scheduling;

internal static class ManualWorkRows
{
    internal const string Kind = "manual.work-run";
    internal static BlobReference? Find(SqliteConnection connection, SqliteTransaction transaction, Guid operationId) =>
        PluginWorkRuns.Find(connection, transaction, operationId, "manual");

    internal static IReadOnlyList<(string OperationId, BlobReference Reference, long Ordinal)> RecentOrPending(
        SqliteConnection connection, SqliteTransaction transaction, string extensionId, string providerId, Guid taskId, int recentLimit)
    {
        const int maximumPending = 4096;
        using var command = DatabaseConnections.Command(connection, transaction,
            "WITH recent AS (SELECT m.operation_id FROM main.plugin_work_runs m JOIN main.operations o USING(operation_id) " +
            "WHERE m.kind='manual' AND m.extension_id=$0 AND m.provider_id=$1 AND m.task_id=$2 ORDER BY o.rowid DESC LIMIT $3) " +
            "SELECT m.operation_id,m.relative_path,m.size_bytes,m.sha256,o.rowid FROM main.plugin_work_runs m " +
            "LEFT JOIN main.operations o USING(operation_id) " +
            "WHERE m.kind='manual' AND m.extension_id=$0 AND m.provider_id=$1 AND m.task_id=$2 " +
            "AND (o.rowid IS NULL OR m.result_json IS NULL OR m.operation_id IN (SELECT operation_id FROM recent)) LIMIT $4;",
            extensionId, providerId, taskId.ToString("D"), recentLimit, maximumPending + recentLimit + 1);
        var result = new List<(string, BlobReference, long)>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            if (rows.IsDBNull(4) || result.Count == maximumPending + recentLimit) throw ManualWorkCodec.Invalid();
            result.Add((rows.GetString(0), new(rows.GetString(1), rows.GetInt64(2), rows.GetString(3)), rows.GetInt64(4)));
        }
        return result;
    }

    internal static IEnumerable<(string OperationId, BlobReference Reference, long Ordinal)> ForTask(
        SqliteConnection connection, SqliteTransaction transaction, string extensionId, string providerId, Guid taskId)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT m.operation_id,m.relative_path,m.size_bytes,m.sha256,o.rowid FROM main.plugin_work_runs m " +
            "LEFT JOIN main.operations o USING(operation_id) WHERE m.kind='manual' AND m.extension_id=$0 AND m.provider_id=$1 AND m.task_id=$2;",
            extensionId, providerId, taskId.ToString("D"));
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            if (rows.IsDBNull(4)) throw ManualWorkCodec.Invalid();
            yield return (rows.GetString(0), new(rows.GetString(1), rows.GetInt64(2), rows.GetString(3)), rows.GetInt64(4));
        }
    }

    internal static ManualWorkState Read(RuntimeInstance instance, ContractReader contracts, SqliteConnection connection,
        SqliteTransaction transaction, BlobReference reference)
    {
        var codec = new ManualWorkCodec(instance, contracts);
        return Read(codec, connection, transaction, codec.Read(reference));
    }

    internal static ManualWorkState Read(ManualWorkCodec codec, SqliteConnection connection, SqliteTransaction transaction,
        ManualWorkSnapshot source)
    {
        var operation = RequireSaved(connection, transaction, source);
        var beginRef = Leaf(connection, transaction, source.Document.OperationId, "begin");
        var resultRef = Leaf(connection, transaction, source.Document.OperationId, "result");
        var state = new ManualWorkState(source, beginRef, beginRef is null ? null : codec.ReadDocument<ManualWorkBegin>(beginRef),
            resultRef, resultRef is null ? null : codec.ReadDocument<ManualWorkResult>(resultRef));
        ManualWorkCodec.Require(state);
        if (operation.Status != (state.Result is null ? "accepted" : "completed")) throw ManualWorkCodec.Invalid();
        return state;
    }

    internal static void Insert(SqliteConnection connection, SqliteTransaction transaction, ManualWorkSnapshot source, DateTimeOffset observedAt)
    {
        using var pending = DatabaseConnections.Command(connection, transaction, "SELECT count(*) FROM plugin_work_runs WHERE kind='manual' AND result_json IS NULL;");
        if ((long)pending.ExecuteScalar()! >= 4096) throw new IOException("manual_work_capacity");
        if (!OperationRows.Accept(connection, transaction, ManualWorkCodec.Identity(source), observedAt).IsNew) throw new OperationConflictException();
        using var insert = DatabaseConnections.Command(connection, transaction, "INSERT INTO plugin_work_runs(run_key,kind,operation_id,extension_id,provider_id,task_id,relative_path,size_bytes,sha256) VALUES($0,'manual',$0,$1,$2,$3,$4,$5,$6);",
            source.Document.OperationId.ToString("D"), source.Document.ExtensionId, source.Document.ProviderId, source.Document.Task.TaskId.ToString("D"),
            source.Reference.RelativePath, source.Reference.SizeBytes, source.Reference.Sha256);
        insert.ExecuteNonQuery();
    }

    private static OperationAcceptance RequireSaved(SqliteConnection connection, SqliteTransaction transaction, ManualWorkSnapshot source)
    {
        var document = source.Document;
        var reference = source.Reference;
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT relative_path,size_bytes,sha256,extension_id,provider_id,task_id FROM plugin_work_runs WHERE operation_id=$0 AND kind='manual';",
            document.OperationId.ToString("D"));
        using (var row = command.ExecuteReader())
            if (!row.Read() || row.GetString(0) != reference.RelativePath || row.GetInt64(1) != reference.SizeBytes || row.GetString(2) != reference.Sha256 ||
                row.GetString(3) != document.ExtensionId || row.GetString(4) != document.ProviderId ||
                row.GetString(5) != document.Task.TaskId.ToString("D")) throw ManualWorkCodec.Invalid();
        return OperationRows.ReadExisting(connection, transaction, ManualWorkCodec.Identity(source)) ?? throw ManualWorkCodec.Invalid();
    }

    internal static BlobReference? Leaf(SqliteConnection connection, SqliteTransaction transaction, Guid id, string kind) =>
        PluginWorkRuns.Leaf(connection, transaction, id, kind);

    internal static void Append(SqliteConnection connection, SqliteTransaction transaction, ManualWorkSnapshot source, string kind, BlobReference reference)
    {
        RequireSaved(connection, transaction, source);
        PluginWorkRuns.Append(connection, transaction, source.Document.OperationId, kind, reference);
    }
}
