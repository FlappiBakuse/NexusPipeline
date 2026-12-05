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
            command.CommandText = "SELECT o.operation_id,o.operation_kind,o.status FROM main.operations o WHERE " +
                "o.operation_kind IN ('configuration.save-batch','configuration.patch-batch','configuration.import-batch') OR " +
                "EXISTS(SELECT 1 FROM main.configuration_batch_results h WHERE h.operation_id=o.operation_id) OR " +
                "EXISTS(SELECT 1 FROM main.configuration_batch_items i WHERE i.operation_id=o.operation_id) LIMIT 4097;";
            var operations = new List<(Guid Id, string Kind, string Status)>();
            using (var row = command.ExecuteReader())
                while (row.Read()) operations.Add((Guid.Parse(row.GetString(0)), row.GetString(1), row.GetString(2)));
            if (operations.Count > 4096) throw new IOException("configuration_batch_inventory_limit");
            var codec = new ConfigurationSnapshotCodec(new(instance, contracts));
            foreach (var operation in operations)
            {
                var result = BatchResultRows.Read(connection, transaction, operation.Id);
                if (operation.Status != "completed" || operation.Kind is not ("configuration.save-batch" or "configuration.patch-batch" or "configuration.import-batch" or
                    "configuration.edit.save" or "configuration.edit.save-binding" or "configuration.run.sync" or "configuration.run.finish") ||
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
