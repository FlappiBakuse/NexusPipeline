using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Storage.Settings;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage.Notifications;

internal sealed record NotificationConfigTask(Guid Id, long Revision, string Name, string Remark, NotificationTaskKind Kind,
    bool IsEnabled, Guid ChannelId);
internal sealed record NotificationConfigChannel(Guid Id, NotificationChannelConfiguration Configuration,
    IReadOnlyDictionary<string, Guid> Secrets);
internal enum NotificationRouteOwner { Account, Binding, Queue }
internal sealed record NotificationConfigRoute(NotificationRouteOwner Owner, Guid SourceId, bool Enabled,
    bool? SyncEnabled, ImmutableArray<Guid> TaskIds);
internal sealed class NotificationConfigurationUnavailable(Exception? inner = null)
    : IOException("notification_configuration_unavailable", inner);

internal sealed record NotificationConfigDocument(long Revision, int MaximumTasks, ImmutableArray<NotificationConfigTask> Tasks,
    ImmutableArray<NotificationConfigChannel> Channels, ImmutableArray<NotificationConfigRoute> Routes)
{
    internal const string FileName = "notifications.json";
    internal static NotificationConfigDocument Empty { get; } = new(0, 10, [], [], []);

    internal static NotificationConfigDocument Decode(JsonElement value)
    {
        var document = value.Deserialize<NotificationConfigDocument>(RuntimeConfigStore.Json) ?? throw Invalid();
        if (document.Tasks.IsDefault || document.Channels.IsDefault || document.Routes.IsDefault ||
            document.Tasks.Length != document.Channels.Length || document.Tasks.Length > 99 ||
            document.Tasks.Any(task => task is null || task.ChannelId == Guid.Empty) ||
            document.Channels.Any(channel => channel is null || channel.Id == Guid.Empty || channel.Secrets is null ||
                channel.Secrets.Any(secret => secret.Value == Guid.Empty || !SecretFields.Contains(secret.Key))) ||
            document.Tasks.Select(task => task.ChannelId).Distinct().Count() != document.Channels.Length ||
            !document.Tasks.Select(task => task.ChannelId).ToHashSet().SetEquals(document.Channels.Select(channel => channel.Id)))
            throw Invalid();
        var catalog = document.Catalog();
        NotificationTaskPolicy.Validate(catalog);
        var routes = new HashSet<(NotificationRouteOwner, Guid)>();
        foreach (var route in document.Routes)
        {
            if (route is null || !Enum.IsDefined(route.Owner) || route.SourceId == Guid.Empty ||
                (route.SyncEnabled is not null) != (route.Owner == NotificationRouteOwner.Account) ||
                !routes.Add((route.Owner, route.SourceId))) throw Invalid();
            NotificationRoutingPolicy.RequireSelection(route.TaskIds);
        }
        return document;
    }

    private static readonly HashSet<string> SecretFields = Enum.GetValues<NotificationSecretField>()
        .Select(NotificationSecretFields.Name).ToHashSet(StringComparer.Ordinal);

    internal NotificationTaskCatalog Catalog()
    {
        var channels = Channels.ToDictionary(channel => channel.Id);
        return new(Revision, MaximumTasks, Tasks.Select(task => new NotificationTaskDefinition(task.Id, task.Revision,
            task.Name, task.Remark, task.Kind, task.IsEnabled, channels[task.ChannelId].Configuration)).ToImmutableArray());
    }

    internal Guid? SecretId(Guid taskId, NotificationSecretField field)
    {
        var task = Tasks.SingleOrDefault(item => item.Id == taskId);
        if (task is null) return null;
        var channel = Channels.Single(item => item.Id == task.ChannelId);
        return channel.Secrets.TryGetValue(NotificationSecretFields.Name(field), out var secret) ? secret : null;
    }

    internal void RequireSecret(Guid taskId, NotificationSecretField field, Guid? expected)
    {
        if (SecretId(taskId, field) != expected) throw new NotificationTaskException("notification_secret_reference_conflict");
    }

    internal static NotificationConfigDocument Read(RuntimeInstance instance)
    {
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        return Read(connection, transaction);
    }

    internal static NotificationConfigDocument Read(SqliteConnection connection, SqliteTransaction? transaction) =>
        NotificationConfigVersion.Read(connection, transaction, Read(DatabaseConnections.Configuration(connection, transaction)));

    private static NotificationConfigDocument Read(RuntimeConfigStore store)
    {
        try { return Decode(store.ReadDocument(FileName)); }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or NotificationTaskException)
        { throw new NotificationConfigurationUnavailable(error); }
    }

    internal void RequireCatalog(NotificationTaskCatalog expected)
    {
        if (Revision != expected.Revision || MaximumTasks != expected.MaximumTasks || !Catalog().Tasks.SequenceEqual(expected.Tasks))
            throw new NotificationTaskException("notification_revision_conflict");
    }

    internal static NotificationConfigDocument PrepareInside(RuntimeInstance instance, SqliteConnection connection, SqliteTransaction transaction,
        Guid operationId, NotificationTaskCatalog before, NotificationTaskCatalog after, Guid? taskId, ImmutableArray<NotificationSecretChange> changes)
    {
        var store = DatabaseConnections.Configuration(connection, transaction);
        var snapshot = store.Read();
        var current = NotificationConfigVersion.Read(connection, transaction, FromSnapshot(snapshot));
        current.RequireCatalog(before);
        foreach (var change in changes) current.RequireSecret(taskId!.Value, change.Field, change.Before.SecretId);
        var channels = current.Tasks.ToDictionary(task => task.Id, task => task.ChannelId);
        var tasks = after.Tasks.Select(task => new NotificationConfigTask(task.Id, task.Revision, task.Name, task.Remark,
            task.Kind, task.IsEnabled, channels.GetValueOrDefault(task.Id, task.Id))).ToImmutableArray();
        var next = new NotificationConfigDocument(after.Revision, after.MaximumTasks, tasks,
            after.Tasks.Zip(tasks).Select(item => new NotificationConfigChannel(item.Second.ChannelId, item.First.Configuration,
                SecretFieldRows.ReadNotificationFields(connection, transaction, instance.InstanceId, item.First.Id)
                    .Where(field => field.Value.SecretId is not null).ToDictionary(field => NotificationSecretFields.Name(field.Key),
                        field => field.Value.SecretId!.Value))).ToImmutableArray(), current.Routes);
        store.PrepareInside(connection, transaction, snapshot.Revision,
            new(StringComparer.Ordinal) { [FileName] = RuntimeConfigStore.Encode(next) },
            static () => new NotificationTaskException("notification_revision_conflict"), notificationOperationId: operationId);
        return next;
    }

    internal static NotificationConfigDocument FromSnapshot(RuntimeConfigSnapshot snapshot)
    {
        if (snapshot.Diagnostics.Any(issue => issue.FileName is FileName or RuntimeConfigStore.PendingFile) ||
            !snapshot.Files.TryGetValue(FileName, out var value)) throw new NotificationConfigurationUnavailable();
        return Decode(value);
    }

    private static JsonException Invalid() => new("notification_config_invalid");
}
