using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage.Scheduling;

internal static class ScheduleWaitingCapacity
{
    internal const int Maximum = 4096;
    private const string PendingOccurrences = """
        FROM main.scheduled_occurrences candidate
        WHERE NOT EXISTS (SELECT 1 FROM main.operations o WHERE o.operation_id=candidate.start_operation_id)
        AND NOT EXISTS (SELECT 1 FROM main.schedule_occurrence_outcomes b WHERE b.occurrence_id=candidate.occurrence_id)
        """;
    internal static long CountInside(SqliteConnection connection, SqliteTransaction transaction) =>
        CountOrdinaryInside(connection, transaction) + CountProviderInside(connection, transaction);

    internal static void Enqueue(SqliteConnection connection, SqliteTransaction transaction, Guid occurrenceId) =>
        DatabaseConnections.Execute(connection, transaction, $"""
            INSERT INTO scheduled_occurrences_waiting
            SELECT candidate.occurrence_id,candidate.trigger_utc_minute {PendingOccurrences}
            AND candidate.occurrence_id=$0;
            """, occurrenceId);

    internal static void RetireStart(SqliteConnection connection, SqliteTransaction transaction, Guid operationId) =>
        DatabaseConnections.Execute(connection, transaction, """
            DELETE FROM scheduled_occurrences_waiting WHERE occurrence_id=
                (SELECT occurrence_id FROM scheduled_occurrences WHERE start_operation_id=$0);
            """, operationId);

    internal static void RetireOccurrence(SqliteConnection connection, SqliteTransaction transaction, Guid occurrenceId) =>
        DatabaseConnections.Execute(connection, transaction,
            "DELETE FROM scheduled_occurrences_waiting WHERE occurrence_id=$0;", occurrenceId);

    internal static IReadOnlyList<Guid> ReadPageInside(SqliteConnection connection, SqliteTransaction transaction, int limit)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT occurrence_id FROM scheduled_occurrences_waiting
            ORDER BY trigger_utc_minute,occurrence_id LIMIT $0;
            """, limit);
        var ids = new List<Guid>();
        using var rows = command.ExecuteReader();
        while (rows.Read()) ids.Add(Guid.ParseExact(rows.GetString(0), "D"));
        return ids;
    }

    internal static IReadOnlyList<(Guid Id, Guid? Minute)> ReadActivityCandidatesInside(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT c.occurrence_id,0,c.first_operation_id FROM scheduled_occurrences_waiting p
            CROSS JOIN scheduled_occurrences c ON c.occurrence_id=p.occurrence_id
            UNION ALL
            SELECT c.occurrence_id,1,NULL FROM main.startup_queue_occurrences c
            LEFT JOIN main.operations o ON o.operation_id=c.start_operation_id
            LEFT JOIN main.startup_queue_outcomes b ON b.occurrence_id=c.occurrence_id
            WHERE o.operation_id IS NULL AND b.occurrence_id IS NULL ORDER BY 1 LIMIT 8193;
            """);
        var ids = new List<(Guid, Guid?)>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            if (ids.Count == 8192) throw new IOException("schedule_pending_capacity");
            var minute = rows.GetInt32(1) == 1 ? (Guid?)null : Guid.ParseExact(rows.GetString(2), "D");
            ids.Add((StartupQueueRows.ParseId(rows.GetString(0)), minute));
        }
        return ids;
    }

    internal static void VerifyInventory(SqliteConnection connection, SqliteTransaction transaction)
    {
        if (CountInside(connection, transaction) > Maximum) throw new IOException("schedule_waiting_capacity");
        using var check = DatabaseConnections.Command(connection, transaction, $"""
            WITH expected AS (SELECT candidate.occurrence_id,candidate.trigger_utc_minute {PendingOccurrences})
            SELECT EXISTS(SELECT * FROM expected EXCEPT SELECT * FROM scheduled_occurrences_waiting)
                OR EXISTS(SELECT * FROM scheduled_occurrences_waiting EXCEPT SELECT * FROM expected);
            """);
        if ((long)check.ExecuteScalar()! != 0) throw new IOException("schedule_waiting_unbound");
    }

    private static long CountOrdinaryInside(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = DatabaseConnections.Command(connection, transaction, "SELECT count(*) FROM scheduled_occurrences_waiting;");
        return (long)command.ExecuteScalar()!;
    }

    private static long CountProviderInside(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = DatabaseConnections.Command(connection, transaction, "SELECT count(*) FROM main.scheduled_provider_pending;");
        return (long)command.ExecuteScalar()!;
    }
}
