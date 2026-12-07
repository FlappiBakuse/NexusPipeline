using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Scheduling;

internal static class PluginWorkRuns
{
    internal static BlobReference? Find(SqliteConnection connection, SqliteTransaction? transaction, Guid id, string source)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT relative_path,size_bytes,sha256 FROM plugin_work_runs WHERE operation_id=$0 AND kind=$1;", id.ToString("D"), source);
        using var row = command.ExecuteReader();
        return row.Read() ? new(row.GetString(0), row.GetInt64(1), row.GetString(2)) : null;
    }

    internal static BlobReference? Leaf(SqliteConnection connection, SqliteTransaction? transaction, Guid id, string leaf)
    {
        var column = Column(leaf);
        using var command = DatabaseConnections.Command(connection, transaction,
            $"SELECT {column} FROM plugin_work_runs WHERE operation_id=$0;", id.ToString("D"));
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<BlobReference>(json, RuntimeDocumentFile.Json) : null;
    }

    internal static void Append(SqliteConnection connection, SqliteTransaction transaction, Guid id, string leaf, BlobReference reference)
    {
        if (Leaf(connection, transaction, id, leaf) is { } existing)
        {
            if (existing == reference) return;
            throw new IOException("plugin_work_state_changed");
        }
        var column = Column(leaf);
        if (DatabaseConnections.Execute(connection, transaction,
            $"UPDATE plugin_work_runs SET {column}=$0 WHERE operation_id=$1 AND {column} IS NULL AND result_json IS NULL;",
            JsonSerializer.Serialize(reference, RuntimeDocumentFile.Json), id) != 1)
            throw new IOException("plugin_work_state_changed");
        if (leaf == "result" && DatabaseConnections.Execute(connection, transaction,
            "UPDATE operations SET status='completed' WHERE operation_id=$0 AND status='accepted';", id) != 1)
            throw new IOException("plugin_work_state_changed");
    }

    internal static IReadOnlyList<ManualWorkState> PendingManual(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts) =>
        ReadRuns(database, "manual", true, (connection, transaction, reference) =>
            ManualWorkRows.Read(instance, contracts, connection, transaction, reference));

    internal static IReadOnlyList<ScheduledProviderState> PendingScheduled(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
    {
        var evidence = new ScheduledProviderEvidence(instance, contracts);
        return ReadRuns(database, "scheduled", true, (connection, transaction, reference) => evidence.Read(reference, connection, transaction));
    }

    internal static void VisitManual(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, Action<ManualWorkState> visit)
    {
        foreach (var state in ReadRuns(database, "manual", false,
            (connection, transaction, reference) => ManualWorkRows.Read(instance, contracts, connection, transaction, reference)))
            visit(state);
    }

    internal static void VisitScheduled(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, Action<ScheduledProviderState> visit)
    {
        var evidence = new ScheduledProviderEvidence(instance, contracts);
        foreach (var state in ReadRuns(database, "scheduled", false, (connection, transaction, reference) => evidence.Read(reference, connection, transaction)))
            visit(state);
    }

    private static IReadOnlyList<T> ReadRuns<T>(NexusStateDatabase database, string kind, bool pendingOnly,
        Func<SqliteConnection, SqliteTransaction, BlobReference, T> decode)
    {
        using var connection = database.Open();
        using var transaction = DatabaseConnections.BeginRead(connection);
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT relative_path,size_bytes,sha256 FROM plugin_work_runs WHERE kind=$0 " +
            (pendingOnly ? "AND result_json IS NULL " : "") + "ORDER BY operation_id;", kind);
        var references = new List<BlobReference>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) references.Add(new(rows.GetString(0), rows.GetInt64(1), rows.GetString(2)));
        return references.Select(reference => decode(connection, transaction, reference)).ToArray();
    }

    private static string Column(string leaf) => leaf switch
    {
        "begin" => "begin_json",
        "close" => "close_json",
        "result" => "result_json",
        _ => throw new ArgumentException("plugin_work_state_invalid", nameof(leaf))
    };
}
