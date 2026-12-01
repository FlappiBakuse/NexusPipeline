using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Automation;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage.Automation;

internal sealed record AutomationDeclarations(
    IReadOnlyDictionary<Guid, AutomationCompletionAction> QueueActions,
    IReadOnlyDictionary<Guid, ImmutableArray<AutomationAdapterResource>> ScriptResources);

internal static class AutomationDeclarationRows
{
    internal static AutomationDeclarations Read(StateDatabase database, Guid[] queues, Guid[] scripts)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true,
            domains: DatabaseDomain.Runtime | DatabaseDomain.Automation);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var actions = Read(connection, transaction, queues, """
            SELECT queue_id,completion_action FROM automation.queues JOIN json_each($ids) AS requested ON queue_id=requested.value;
            """, row => (AutomationCompletionAction)row.GetInt32(1));
        var resources = Read(connection, transaction, scripts, """
            SELECT automation_id,adapter_resources_json FROM automation.automations JOIN json_each($ids) AS requested ON automation_id=requested.value;
            """, row => AutomationAdapterCodec.Decode(row.GetString(1)));
        transaction.Commit();
        return new(actions, resources);
    }

    private static Dictionary<Guid, T> Read<T>(SqliteConnection connection, SqliteTransaction transaction, Guid[] ids,
        string sql, Func<SqliteDataReader, T> decode)
    {
        var found = new Dictionary<Guid, T>();
        if (ids.Length == 0) return found;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        command.Parameters.AddWithValue("$ids", JsonSerializer.Serialize(ids));
        using var reader = command.ExecuteReader();
        while (reader.Read()) found.Add(AutomationRows.Id(reader, 0), decode(reader));
        return found;
    }
}
