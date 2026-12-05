using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Notifications;

internal sealed class PreparedNotificationSelections(NexusStateDatabase database, NotificationTaskCatalog tasks)
{
    internal static PreparedNotificationSelections Capture(NexusStateDatabase database)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        return new(database, NotificationConfigDocument.Read(connection, transaction).Catalog());
    }

    internal void RequireChanges(AutomationCatalog before, AutomationChanges changes)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        RequireChangesInside(connection, transaction, before, changes);
        transaction.Commit();
    }

    internal void RequireChangesInside(SqliteConnection connection, SqliteTransaction transaction,
        AutomationCatalog before, AutomationChanges changes)
    {
        RequireCurrentInside(connection, transaction);
        var known = tasks.Tasks.Select(item => item.Id).ToHashSet();
        var accounts = before.Users.ToDictionary(item => item.Id);
        foreach (var candidate in changes.Users)
            _ = NotificationTaskPolicy.ValidateSelectionIds(known, new(candidate.BindingOverrides.Notification.NotificationTaskIds),
                accounts.TryGetValue(candidate.Id, out var previous) ? new(previous.BindingOverrides.Notification.NotificationTaskIds) : null);
        var bindings = before.Bindings.ToDictionary(item => item.Id);
        foreach (var candidate in changes.Bindings)
            _ = NotificationTaskPolicy.ValidateSelectionIds(known, new(candidate.NotificationTaskIds),
                bindings.TryGetValue(candidate.Id, out var previous) ? new(previous.NotificationTaskIds) : null);
        var queues = before.Queues.ToDictionary(item => item.Id);
        foreach (var candidate in changes.Queues)
            _ = NotificationTaskPolicy.ValidateSelectionIds(known, new(candidate.NotificationTaskIds),
                queues.TryGetValue(candidate.Id, out var previous) ? new(previous.NotificationTaskIds) : null);
    }

    internal void RequireCurrentInside(SqliteConnection connection, SqliteTransaction transaction) =>
        NotificationConfigDocument.Read(connection, transaction).RequireCatalog(tasks);
}
