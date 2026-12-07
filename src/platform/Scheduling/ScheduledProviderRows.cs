using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Operations;
using System.Globalization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Scheduling;

internal static class ScheduledProviderRows
{
    internal const string Kind = "schedule.provider-invoke";
    internal static OperationIdentity Identity(ScheduledProviderSnapshot source) => new(source.Document.OperationId,
        "host:scheduled-provider", source.Reference.Sha256, Kind);

    internal static BlobReference? Find(SqliteConnection connection, SqliteTransaction? transaction, Guid occurrence) =>
        PluginWorkRuns.Find(connection, transaction, occurrence, "scheduled");

    internal static void InsertInside(SqliteConnection connection, SqliteTransaction transaction,
        ScheduledProviderSnapshot source, DateTimeOffset observedAt)
    {
        var document = source.Document;
        var minute = ScheduleMinuteRows.ReadMinute(connection, transaction, document.MinuteOperationId, document.InstanceId) ??
            throw ScheduledProviderCodec.Invalid();
        if (minute.Scan.HighestUtcMinute != document.TriggerUtcMinute || minute.ObservedAtUtc != document.ObservedAtUtc)
            throw ScheduledProviderCodec.Invalid();
        _ = OperationRows.Accept(connection, transaction, Identity(source), observedAt);
        using var command = DatabaseConnections.Command(connection, transaction,
            "INSERT INTO plugin_work_runs(run_key,kind,operation_id,minute_id,extension_id,provider_id,task_id,local_date,local_minute,relative_path,size_bytes,sha256) VALUES($0,'scheduled',$1,$2,$3,$4,$5,$6,$7,$8,$9,$10);",
            document.Invocation.OccurrenceId.ToString("D"), document.OperationId.ToString("D"), document.MinuteOperationId.ToString("D"),
            document.ExtensionId, document.ProviderId, document.Task.TaskId.ToString("D"), document.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            document.Task.LocalMinute, source.Reference.RelativePath, source.Reference.SizeBytes, source.Reference.Sha256);
        command.ExecuteNonQuery();

    }

    internal static IEnumerable<(string OperationId, BlobReference Reference, long Ordinal, bool NeedsProof)> TaskCandidates(
        SqliteConnection connection, SqliteTransaction transaction, string extensionId, string providerId)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT s.operation_id,s.relative_path,s.size_bytes,s.sha256,o.rowid, " +
            "s.result_json IS NULL " +
            "FROM plugin_work_runs s LEFT JOIN main.operations o USING(operation_id) " +
            "WHERE s.kind='scheduled' AND s.extension_id=$0 AND s.provider_id=$1 ORDER BY o.rowid DESC;", extensionId, providerId);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            if (rows.IsDBNull(4)) throw ScheduledProviderCodec.Invalid();
            yield return (rows.GetString(0), new(rows.GetString(1), rows.GetInt64(2), rows.GetString(3)),
                rows.GetInt64(4), rows.GetBoolean(5));
        }
    }

    internal static OperationAcceptance RequireSaved(SqliteConnection connection, SqliteTransaction transaction, ScheduledProviderSnapshot source)
    {
        var document = source.Document;
        var minute = ScheduleMinuteRows.ReadMinute(connection, transaction, document.MinuteOperationId, document.InstanceId) ??
            throw ScheduledProviderCodec.Invalid();
        if (minute.Scan.HighestUtcMinute != document.TriggerUtcMinute || minute.ObservedAtUtc != document.ObservedAtUtc)
            throw ScheduledProviderCodec.Invalid();
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT relative_path,size_bytes,sha256,operation_id,minute_id,extension_id,provider_id,task_id,local_date,local_minute " +
            "FROM plugin_work_runs WHERE operation_id=$0 AND kind='scheduled';",
            document.Invocation.OccurrenceId.ToString("D"));
        using var row = command.ExecuteReader();
        var reference = source.Reference;
        if (!row.Read() || row.GetString(0) != reference.RelativePath || row.GetInt64(1) != reference.SizeBytes ||
            row.GetString(2) != reference.Sha256) throw ScheduledProviderCodec.Invalid();
        var operation = OperationRows.ReadExisting(connection, transaction, Identity(source)) ?? throw ScheduledProviderCodec.Invalid();
        if (row.GetString(3) != document.OperationId.ToString("D") || row.GetString(4) != document.MinuteOperationId.ToString("D") ||
            row.GetString(5) != document.ExtensionId || row.GetString(6) != document.ProviderId || row.GetString(7) != document.Task.TaskId.ToString("D") ||
            row.GetString(8) != document.LocalDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) || row.GetInt32(9) != document.Task.LocalMinute)
            throw ScheduledProviderCodec.Invalid();
        return operation;
    }

    internal static BlobReference? Leaf(SqliteConnection connection, SqliteTransaction? transaction, Guid occurrence, string leaf) =>
        PluginWorkRuns.Leaf(connection, transaction, occurrence, leaf);

    internal static void AppendLeafInside(SqliteConnection connection, SqliteTransaction transaction, ScheduledProviderSnapshot source,
        string leaf, BlobReference reference)
    {
        RequireSaved(connection, transaction, source);
        PluginWorkRuns.Append(connection, transaction, source.Document.OperationId, leaf, reference);
    }

    internal static void RequireCapacity(SqliteConnection connection, SqliteTransaction transaction, int additions)
    {
        if (additions is < 0 or > ScheduleWaitingCapacity.Maximum) throw ScheduledProviderCodec.Invalid();
        if (ScheduleWaitingCapacity.CountInside(connection, transaction) + additions > ScheduleWaitingCapacity.Maximum)
            throw new IOException("schedule_waiting_capacity");
    }

    internal static void RequireOpen(SqliteConnection connection, SqliteTransaction transaction, ScheduledProviderSnapshot source, bool requireBegin)
    {
        var operation = RequireSaved(connection, transaction, source);
        var id = source.Document.Invocation.OccurrenceId;
        if (Leaf(connection, transaction, id, "close") is not null || Leaf(connection, transaction, id, "result") is not null ||
            requireBegin && Leaf(connection, transaction, id, "begin") is null) throw new IOException("scheduled_provider_dispatch_closed");
        if (operation.Status != "accepted") throw ScheduledProviderCodec.Invalid();
    }
}
