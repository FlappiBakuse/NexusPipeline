using NexusPipeline.Platform.Composition;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

internal static class ConfigurationBatchInventory
{
    internal static void VerifyReadOnly(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
    {
        try
        {
            using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
            using var transaction = DatabaseConnections.BeginRead(connection);
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = """
                SELECT o.operation_id,o.operation_kind,o.status FROM operations o
                LEFT JOIN operation_deduplication d USING(operation_id)
                WHERE o.operation_kind IN ('configuration.save-batch','configuration.patch-batch','configuration.import-batch',
                    'configuration.edit.save','configuration.edit.save-binding')
                    OR (o.operation_kind IN ('configuration.run.sync','configuration.run.finish') AND d.receipt_json IS NOT NULL);
                """;
            var operations = new List<(Guid Id, string Kind, string Status)>();
            using (var row = command.ExecuteReader())
                while (row.Read()) operations.Add((Guid.Parse(row.GetString(0)), row.GetString(1), row.GetString(2)));
            var codec = new ConfigurationSnapshotCodec(new(instance, contracts));
            foreach (var operation in operations)
            {
                var result = ConfigurationBatchReceipt.Read(connection, transaction, operation.Id);
                if (operation.Status != "completed" ||
                    (result.SourceRequestDigest is not null) != (operation.Kind is "configuration.patch-batch" or "configuration.import-batch"))
                    throw new IOException("configuration_batch_operation_unbound");
                foreach (var item in result.Items)
                {
                    var saved = ConfigurationRevisionRows.Read(connection, transaction, item.Address, item.Revision, codec, null).Revision;
                    var binding = database.AutomationConfig.FindBinding(item.Address.BindingId, transaction);
                    if (binding is not null && (saved.UserId != binding.UserId || saved.ScriptId != binding.ScriptId))
                        throw new IOException("configuration_batch_owner_unbound");
                }
            }
        }
        catch (Exception error) when (error is ConfigurationException or ArgumentException or FormatException or InvalidOperationException or OverflowException)
        { throw new IOException("configuration_batch_metadata_unrecognized", error); }
    }
}
