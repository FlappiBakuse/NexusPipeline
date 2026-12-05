using Microsoft.Data.Sqlite;

namespace NexusPipeline.Platform.Storage.Sqlite;

internal sealed class DatabaseChanges : IDisposable
{
    private readonly SqliteConnection _connection;
    internal DatabaseDomain Domains { get; private set; }
    internal ControlStatisticsFields ControlStatistics { get; private set; }
    internal bool SchedulePlansChanged { get; private set; }
    internal bool RetentionChanged { get; private set; }
    internal Dictionary<string, HashSet<long>> Rows { get; } = new(StringComparer.Ordinal);

    internal DatabaseChanges(SqliteConnection connection, IStateDatabaseHooks hooks)
    {
        _connection = connection;
        SQLitePCL.raw.sqlite3_update_hook(connection.Handle!, (_, operation, database, table, rowId) =>
        {
            var name = database.utf8_to_string();
            if (name == "temp") return;
            var target = table.utf8_to_string();
            SchedulePlansChanged |= target is "extension_documents";
            RetentionChanged |= target is "notification_deliveries" or "notification_receipt_progress" or "settings_current";
            Domains |= DatabaseTables.Domain(target);
            ControlStatistics |= target switch
            {
                "operations" => ControlStatisticsFields.Pending,
                "attempt_receipts" => ControlStatisticsFields.Attempts,
                "run_records" => ControlStatisticsFields.Runs,
                "automation_catalog_state" => ControlStatisticsFields.Catalog,
                "notification_task_ids" => ControlStatisticsFields.Notifications,
                "settings_current" or "settings_snapshots" or "settings_extensions" => ControlStatisticsFields.Settings,
                _ => 0
            };
            if (operation != SQLitePCL.raw.SQLITE_DELETE && hooks.TracksRow(target))
            {
                if (!Rows.TryGetValue(target, out var rows)) Rows.Add(target, rows = []);
                rows.Add(rowId);
            }
        }, null);
    }

    public void Dispose() => SQLitePCL.raw.sqlite3_update_hook(_connection.Handle!, (SQLitePCL.delegate_update?)null, null);
}

[Flags]
internal enum ControlStatisticsFields
{
    Pending = 1, Attempts = 2, Runs = 4, Catalog = 8, Settings = 16, Notifications = 32,
    All = Pending | Attempts | Runs | Catalog | Settings | Notifications
}

internal readonly record struct ControlStatisticsVersion(long Revision, long Pending, long Attempts, long Runs,
    long Catalog, long Settings, long Notifications)
{
    internal ControlStatisticsVersion Advance(ControlStatisticsFields fields)
    {
        var next = Revision + 1;
        return new(next,
            fields.HasFlag(ControlStatisticsFields.Pending) ? next : Pending,
            fields.HasFlag(ControlStatisticsFields.Attempts) ? next : Attempts,
            fields.HasFlag(ControlStatisticsFields.Runs) ? next : Runs,
            fields.HasFlag(ControlStatisticsFields.Catalog) ? next : Catalog,
            fields.HasFlag(ControlStatisticsFields.Settings) ? next : Settings,
            fields.HasFlag(ControlStatisticsFields.Notifications) ? next : Notifications);
    }

    internal ControlStatisticsFields ChangedSince(ControlStatisticsVersion old)
    {
        var fields = (ControlStatisticsFields)0;
        if (Pending != old.Pending) fields |= ControlStatisticsFields.Pending;
        if (Attempts != old.Attempts) fields |= ControlStatisticsFields.Attempts;
        if (Runs != old.Runs) fields |= ControlStatisticsFields.Runs;
        if (Catalog != old.Catalog) fields |= ControlStatisticsFields.Catalog;
        if (Settings != old.Settings) fields |= ControlStatisticsFields.Settings;
        if (Notifications != old.Notifications) fields |= ControlStatisticsFields.Notifications;
        return fields;
    }
}

internal interface IStateDatabaseHooks
{
    void Initialize(SqliteConnection connection, SqliteTransaction transaction);
    void Commit(SqliteConnection connection, SqliteTransaction transaction, bool durable, Action commit);
    void PublishCommitted(SqliteConnection connection, SqliteTransaction transaction);
    void DiscardUncommitted(SqliteTransaction transaction);
    bool TracksRow(string table);
    void RecordRows(IReadOnlyDictionary<string, HashSet<long>> rows);
}
