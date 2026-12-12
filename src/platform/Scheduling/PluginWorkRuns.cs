using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Scheduling;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Scheduling;

internal sealed record WorkRunBegin(DateTimeOffset ObservedAtUtc, long ConsumedMilliseconds);
internal sealed record WorkRunResult(string Completion, ScheduledBusinessResult? Returned, long? FinalConsumedMilliseconds,
    DateTimeOffset ObservedAtUtc, bool WallClockRegressed, string ReasonCode);

internal static class PluginWorkRuns
{
    internal static string Encode<T>(T value) => JsonSerializer.Serialize(value, RuntimeDocumentFile.Json);
    internal static string Digest(string json) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    internal static ManualWorkState? ReadManual(SqliteConnection connection, SqliteTransaction? transaction, Guid operation) =>
        ReadRun(connection, transaction, operation, "manual", Manual);

    internal static ScheduledProviderState? ReadScheduled(SqliteConnection connection, SqliteTransaction? transaction, Guid operation) =>
        ReadRun(connection, transaction, operation, "scheduled", Scheduled);

    internal static List<ManualWorkState> ManualRuns(NexusStateDatabase database, bool pendingOnly) =>
        ReadRuns(database, "manual", pendingOnly, Manual);

    internal static List<ScheduledProviderState> ScheduledRuns(NexusStateDatabase database, bool pendingOnly) =>
        ReadRuns(database, "scheduled", pendingOnly, Scheduled);

    internal static IEnumerable<(ManualWorkState? Manual, ScheduledProviderState? Scheduled, long Ordinal)> TaskRuns(
        SqliteConnection connection, SqliteTransaction transaction, string extensionId, string providerId, Guid taskId, int recent)
    {
        using var command = DatabaseConnections.Command(connection, transaction, TaskRunQuery,
            extensionId, providerId, taskId.ToString("D"), recent);
        using var row = command.ExecuteReader();
        while (row.Read())
            yield return row.GetString(5) == "manual"
                ? (Manual(row), null, row.GetInt64(6))
                : (null, Scheduled(row), row.GetInt64(6));
    }

    // Keep payloads out of the window sort. The rowid is local to this statement.
    internal const string TaskRunQuery = """
        WITH ranking AS (
            SELECT w.rowid AS id,o.rowid AS ordinal,o.status,w.kind,w.result_json IS NULL AS pending,
                row_number() OVER (PARTITION BY w.kind ORDER BY o.rowid DESC) AS position
            FROM plugin_work_runs w JOIN operations o USING(operation_id)
            WHERE w.kind IN ('scheduled','manual') AND extension_id=$0 AND provider_id=$1 AND owner_task_id=$2
        )
        SELECT w.payload_json,w.begin_json,w.close_json,w.result_json,r.status,r.kind,r.ordinal
        FROM ranking r JOIN plugin_work_runs w ON w.rowid=r.id
        WHERE $3=0 OR r.position<=$3 OR r.pending ORDER BY r.kind,r.ordinal DESC;
        """;

    internal static void Complete(SqliteConnection connection, SqliteTransaction transaction, Guid operation, string result)
    {
        if (DatabaseConnections.Execute(connection, transaction,
            "UPDATE plugin_work_runs SET result_json=$0 WHERE operation_id=$1 AND result_json IS NULL;", result, operation) != 1 ||
            DatabaseConnections.Execute(connection, transaction,
            "UPDATE operations SET status='completed' WHERE operation_id=$0 AND status='accepted';", operation) != 1)
            throw new IOException("plugin_work_state_changed");
    }

    private static T? ReadRun<T>(SqliteConnection connection, SqliteTransaction? transaction, Guid operation, string kind,
        Func<SqliteDataReader, T> read) where T : class
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT payload_json,begin_json,close_json,result_json,status FROM plugin_work_runs JOIN operations USING(operation_id)
            WHERE operation_id=$0 AND kind=$1;
            """, operation.ToString("D"), kind);
        using var row = command.ExecuteReader();
        return row.Read() ? read(row) : null;
    }

    private static List<T> ReadRuns<T>(NexusStateDatabase database, string kind, bool pendingOnly, Func<SqliteDataReader, T> read)
    {
        using var connection = database.Open();
        using var command = DatabaseConnections.Command(connection, null, """
            SELECT payload_json,begin_json,close_json,result_json,status FROM plugin_work_runs JOIN operations USING(operation_id)
            WHERE kind=$0 AND ($1=0 OR result_json IS NULL) ORDER BY operation_id;
            """, kind, pendingOnly);
        using var row = command.ExecuteReader();
        var runs = new List<T>();
        while (row.Read()) runs.Add(read(row));
        return runs;
    }

    private static ManualWorkState Manual(SqliteDataReader row) =>
        new(Read<ManualWorkDocument>(row, 0) ?? throw ManualUnavailable(), Read<WorkRunBegin>(row, 1), Result(row));

    private static ScheduledProviderState Scheduled(SqliteDataReader row) =>
        new(Read<ScheduledProviderDocument>(row, 0) ?? throw ScheduledUnavailable(), Read<WorkRunBegin>(row, 1),
            Read<ScheduledProviderClose>(row, 2), Result(row));

    private static WorkRunResult? Result(SqliteDataReader row)
    {
        var result = Read<WorkRunResult>(row, 3);
        if (row.GetString(4) != (result is null ? "accepted" : "completed")) throw new IOException("plugin_work_state_changed");
        return result;
    }

    private static T? Read<T>(SqliteDataReader row, int index) =>
        row.IsDBNull(index) ? default : JsonSerializer.Deserialize<T>(row.GetString(index), RuntimeDocumentFile.Json);

    internal static IOException ManualUnavailable() => new("manual_work_evidence_unbound");
    internal static IOException ScheduledUnavailable() => new("scheduled_provider_source_unbound");
}

internal static class WorkCalendar
{
    internal static DateOnly Date(DateTimeOffset observedAt, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(observedAt, zone).DateTime);
}
