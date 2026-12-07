using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Scheduling;

internal static class ScheduleWaitingCapacity
{
    internal const int Maximum = 4096;

    internal static long CountInside(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT (SELECT count(*) FROM schedule_state WHERE waiting=1) +
                (SELECT count(*) FROM plugin_work_runs WHERE kind='scheduled' AND result_json IS NULL);
            """);
        return (long)command.ExecuteScalar()!;
    }

    internal static void RetireStart(SqliteConnection connection, SqliteTransaction transaction, Guid operation) =>
        DatabaseConnections.Execute(connection, transaction, "UPDATE schedule_state SET waiting=0 WHERE start_operation_id=$0 AND waiting=1;", operation);

    internal static IReadOnlyList<Guid> ReadPageInside(SqliteConnection connection, SqliteTransaction transaction, int limit)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT occurrence_id FROM schedule_state WHERE waiting=1 ORDER BY utc_minute,occurrence_id LIMIT $0;", limit);
        using var rows = command.ExecuteReader();
        var ids = new List<Guid>();
        while (rows.Read()) ids.Add(Guid.Parse(rows.GetString(0)));
        return ids;
    }

    internal static IReadOnlyList<(Guid Id, bool Startup)> ReadActivityCandidatesInside(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT occurrence_id,0 FROM schedule_state WHERE waiting=1
            UNION ALL
            SELECT c.occurrence_id,1 FROM startup_queue c
            WHERE c.generation IS NOT NULL AND c.reason_code IS NULL
                AND NOT EXISTS(SELECT 1 FROM operations WHERE operation_id=c.start_operation_id)
            ORDER BY 1 LIMIT 8193;
            """);
        var ids = new List<(Guid, bool)>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            if (ids.Count == 8192) throw new IOException("schedule_pending_capacity");
            ids.Add((Guid.Parse(rows.GetString(0)), rows.GetBoolean(1)));
        }
        return ids;
    }

    internal static void RequireCapacity(SqliteConnection connection, SqliteTransaction transaction, int additions)
    {
        if (CountInside(connection, transaction) + additions > Maximum) throw new IOException("schedule_waiting_capacity");
    }

    internal static void VerifyInventory(SqliteConnection connection, SqliteTransaction transaction)
    {
        if (CountInside(connection, transaction) > Maximum) throw new IOException("schedule_waiting_capacity");
    }
}
