using System.Collections.Immutable;
using NexusPipeline.Core.Automation;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage.Automation;

internal sealed record AutomationDeclarations(
    IReadOnlyDictionary<Guid, AutomationCompletionAction> QueueActions,
    IReadOnlyDictionary<Guid, ImmutableArray<AutomationAdapterResource>> ScriptResources);

internal static class AutomationDeclarationRows
{
    internal static AutomationDeclarations Read(NexusStateDatabase database, Guid[] queues, Guid[] scripts)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var catalog = database.AutomationConfig.Read(connection, transaction).Catalog;
        var queueIds = queues.ToHashSet();
        var scriptIds = scripts.ToHashSet();
        var actions = catalog.Queues.Where(item => queueIds.Contains(item.Id)).ToDictionary(item => item.Id, item => item.CompletionAction);
        var resources = catalog.Scripts.Where(item => scriptIds.Contains(item.Id)).ToDictionary(item => item.Id, item => item.AdapterResources);
        transaction.Commit();
        return new(actions, resources);
    }

}
