using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed record IndexedRunLog(RunLogKey Key, int Ordinal, StepEvidenceBinding Binding, RawOutputReference Output)
{
    public int Position { get; init; }
}

internal static class RunLogIndex
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static void Index(SqliteConnection connection, SqliteTransaction transaction, IndexedRunLog log)
    {
        Require(log);
        using var command = DatabaseConnections.Command(connection, transaction, """
            INSERT INTO run_log_files VALUES ($run,$attempt,$step,$role,$ordinal,$json)
            ON CONFLICT(run_id,attempt_id,step_id,role,ordinal) DO UPDATE SET record_json=excluded.record_json
            WHERE run_log_files.record_json=excluded.record_json;
            """);
        Bind(command, log.Key);
        command.Parameters.AddWithValue("$ordinal", log.Ordinal);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(log, Json));
        if (command.ExecuteNonQuery() != 1) throw RunLogFile.Invalid();
    }

    internal static IReadOnlyList<IndexedRunLog> ReadAttempt(RuntimeInstance instance, Guid run, Guid attempt)
    {
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        using var command = DatabaseConnections.Command(connection, null, """
            SELECT record_json FROM run_log_files WHERE run_id=$run AND attempt_id=$attempt ORDER BY step_id,role,ordinal LIMIT 409601;
            """);
        command.Parameters.AddWithValue("$run", run.ToString("D"));
        command.Parameters.AddWithValue("$attempt", attempt.ToString("D"));
        using var rows = command.ExecuteReader();
        var result = new List<IndexedRunLog>();
        while (rows.Read())
        {
            if (result.Count == 409600) throw RunLogFile.Invalid();
            var log = Decode(rows.GetString(0));
            if (log.Key.RunId != run || log.Key.AttemptId != attempt || log.Binding.InstanceId != instance.InstanceId)
                throw RunLogFile.Invalid();
            result.Add(log);
        }
        return result;
    }

    internal static ExecutionLogContent? Read(RuntimeInstance instance, RunLogKey key)
    {
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        using var command = DatabaseConnections.Command(connection, null, """
            SELECT record_json FROM run_log_files
            WHERE run_id=$run AND attempt_id=$attempt AND step_id=$step AND role=$role
              AND ($ordinal IS NULL OR ordinal=$ordinal)
            ORDER BY ordinal LIMIT 100;
            """);
        Bind(command, key);
        command.Parameters.AddWithValue("$ordinal", (object?)key.InvocationOrdinal ?? DBNull.Value);
        using var rows = command.ExecuteReader();
        var logs = new List<IndexedRunLog>();
        while (rows.Read())
        {
            var log = Decode(rows.GetString(0));
            if (log.Key != (key with { InvocationOrdinal = null }) || log.Binding.InstanceId != instance.InstanceId ||
                key.InvocationOrdinal is { } ordinal && ordinal != log.Ordinal) throw RunLogFile.Invalid();
            logs.Add(log);
        }
        return logs.Count == 0 ? null : ExecutionLogAggregation.Create(key, logs.Select(log =>
            (log.Ordinal, log.Output, RawOutputCodec.ReadDirect(instance, log.Binding, log.Output))).ToArray());
    }

    internal static void Require(IndexedRunLog log)
    {
        if (log.Key is null || log.Key.InvocationOrdinal is not null || log.Ordinal is < 1 or > 99 || log.Position is < 0 or > 4095 || log.Binding is null ||
            log.Key.RunId != log.Binding.RunId || log.Key.AttemptId != log.Binding.AttemptId || log.Key.StepId != log.Binding.StepId ||
            !Enum.IsDefined(log.Key.Role) || log.Output is null) throw RunLogFile.Invalid();
    }

    private static IndexedRunLog Decode(string json)
    {
        var log = JsonSerializer.Deserialize<IndexedRunLog>(json, Json) ?? throw RunLogFile.Invalid();
        Require(log);
        return log;
    }

    private static void Bind(SqliteCommand command, RunLogKey key)
    {
        command.Parameters.AddWithValue("$run", key.RunId.ToString("D"));
        command.Parameters.AddWithValue("$attempt", key.AttemptId.ToString("D"));
        command.Parameters.AddWithValue("$step", key.StepId);
        command.Parameters.AddWithValue("$role", (int)key.Role);
    }
}
