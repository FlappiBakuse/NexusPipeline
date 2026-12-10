using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Scheduling;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Records;

internal sealed record DailyOutcomeItem(Guid Id, long[] Succeeded, long[] Failed);
internal sealed record DailyOutcomeSummary(string TimeZone, DateOnly[] Dates, DailyOutcomeItem[] Items);

internal sealed class DailyOutcomeReader(NexusStateDatabase database, TimeProvider clock, TimeZoneInfo? zone = null)
{
    private const int DayCount = 15;

    internal const string ScriptsSql = """
        SELECT d.key,s.script_id,SUM(s.business_outcome=1),SUM(s.business_outcome=3)
        FROM json_each($days) d
        CROSS JOIN main.run_records r INDEXED BY run_records_ended
          ON r.ended_at_utc_ticks>=json_extract(d.value,'$.lo') AND r.ended_at_utc_ticks<json_extract(d.value,'$.hi')
        CROSS JOIN main.script_run_records s ON s.run_id=r.run_id
        WHERE r.history_retired_at_utc_ticks IS NULL AND s.business_outcome IN (1,3)
          -- Read each run's stored scripts once instead of probing its key for every requested ID.
          AND +s.script_id IN (SELECT value FROM json_each($ids))
        GROUP BY d.key,s.script_id;
        """;

    internal const string NotificationsSql = """
        SELECT d.key,n.task_id,SUM(n.status='Succeeded'),SUM(n.status='Failed')
        FROM json_each($days) d
        CROSS JOIN main.notification_deliveries n INDEXED BY notification_deliveries_terminal_summary
          ON n.updated_at>=json_extract(d.value,'$.lo') AND n.updated_at<json_extract(d.value,'$.hi')
        WHERE n.status IN ('Succeeded','Failed')
          AND n.task_id IN (SELECT value FROM json_each($ids))
          AND ($includeTests OR NOT EXISTS (SELECT 1 FROM main.notification_test_results t WHERE t.delivery_id=n.operation_id))
        GROUP BY d.key,n.task_id;
        """;

    internal DailyOutcomeSummary ReadScripts(IEnumerable<Guid> ids) =>
        Read(ids, ScriptsSql, instant => instant.UtcTicks);

    internal DailyOutcomeSummary ReadNotifications(IEnumerable<Guid> ids) =>
        Read(ids, NotificationsSql, instant => instant.ToString("O", CultureInfo.InvariantCulture), database.RuntimeLease?.IsSimulation == true);

    private DailyOutcomeSummary Read<T>(IEnumerable<Guid> ids, string sql, Func<DateTimeOffset, T> bound, bool includeTests = false)
    {
        var timeZone = zone ?? TimeZoneInfo.Local;
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), timeZone).DateTime);
        var first = today.AddDays(1 - DayCount);
        var dates = Enumerable.Range(0, DayCount).Select(first.AddDays).ToArray();
        var items = ids.Distinct().Select(id => new DailyOutcomeItem(id, new long[DayCount], new long[DayCount])).ToArray();
        if (items.Length == 0) return new(timeZone.Id, dates, items);

        var boundaries = Enumerable.Range(0, DayCount + 1)
            .Select(day => bound(ScheduleMinutePolicy.LocalDayStart(first.AddDays(day), timeZone))).ToArray();
        var days = JsonSerializer.Serialize(Enumerable.Range(0, DayCount).Select(day => new { lo = boundaries[day], hi = boundaries[day + 1] }));
        var byId = items.ToDictionary(item => item.Id);
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = Query(connection, sql, days, byId.Keys, includeTests);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var day = rows.GetInt32(0);
            var item = byId[Guid.ParseExact(rows.GetString(1), "D")];
            item.Succeeded[day] = rows.GetInt64(2);
            item.Failed[day] = rows.GetInt64(3);
        }
        return new(timeZone.Id, dates, items);
    }

    internal static SqliteCommand Query(SqliteConnection connection, string sql, string days, IEnumerable<Guid> ids, bool includeTests = false)
    {
        var command = DatabaseConnections.Command(connection, null, sql);
        command.Parameters.AddWithValue("$days", days);
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
        if (sql == NotificationsSql) command.Parameters.AddWithValue("$includeTests", includeTests);
        return command;
    }
}
