using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Notifications;

internal sealed record NotificationConfigTask(Guid Id, long Revision, string Name, string Remark, NotificationTaskKind Kind,
    bool IsEnabled, Guid ChannelId);
internal sealed record NotificationConfigChannel(Guid Id, NotificationChannelConfiguration Configuration,
    IReadOnlyDictionary<string, Guid> Secrets);
internal enum NotificationRouteOwner { Account, Binding, Queue }
internal sealed record NotificationConfigRoute(NotificationRouteOwner Owner, Guid SourceId, bool Enabled,
    bool? SyncEnabled, ImmutableArray<Guid> TaskIds);
internal sealed class NotificationConfigurationUnavailable(Exception? inner)
    : IOException("notification_configuration_unavailable", inner);

internal sealed record NotificationConfigDocument(long Revision, int MaximumTasks, ImmutableArray<NotificationConfigTask> Tasks,
    ImmutableArray<NotificationConfigChannel> Channels, ImmutableArray<NotificationConfigRoute> Routes)
{
    internal const string FileName = "notifications.json";
    internal static NotificationConfigDocument Empty { get; } = new(0, 10, [], [], []);

    internal static NotificationConfigDocument Decode(JsonElement value)
    {
        var document = value.Deserialize<NotificationConfigDocument>(RuntimeDocumentFile.Json) ?? throw Invalid();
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
        NotificationConfigVersion.Read(connection, transaction, Read(DatabaseConfiguration.Open(connection, transaction)));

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
        var store = DatabaseConfiguration.Open(connection, transaction);
        var snapshot = store.Read(true);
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
            new(StringComparer.Ordinal) { [FileName] = RuntimeDocumentFile.Encode(next) },
            static () => new NotificationTaskException("notification_revision_conflict"), notificationOperationId: operationId);
        return next;
    }

    internal static NotificationConfigDocument FromSnapshot(RuntimeConfigSnapshot snapshot)
    {
        if (snapshot.Diagnostics.Any(issue => issue.FileName is FileName or RuntimeConfigStore.PendingFile) ||
            !snapshot.Files.TryGetValue(FileName, out var value)) throw new NotificationConfigurationUnavailable(null);
        return Decode(value);
    }

    private static JsonException Invalid() => new("notification_config_invalid");
}

internal sealed record NotificationConfigVersion(long Revision, string Fingerprint, Dictionary<Guid, string> Tasks)
{
    internal static NotificationConfigVersion Describe(NotificationConfigDocument document)
    {
        var channels = document.Channels.ToDictionary(channel => channel.Id);
        return new(document.Revision, Hash(document with { Routes = [] }).ToString("x16"),
            document.Tasks.ToDictionary(task => task.Id, task => Hash(new { task, channel = channels[task.ChannelId] }).ToString("x16")));
    }

    internal static NotificationConfigDocument Read(SqliteConnection connection, SqliteTransaction? transaction,
        NotificationConfigDocument document)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT json_extract(receipt_json,'$.configVersion') FROM main.notification_config_publication
            JOIN main.operation_deduplication ON operation_id=publication_id WHERE singleton=1;
            """);
        var current = Describe(document);
        var saved = command.ExecuteScalar() is string value
            ? JsonSerializer.Deserialize<NotificationConfigVersion>(value, RuntimeDocumentFile.Json) : null;
        if (saved?.Revision == current.Revision && saved.Fingerprint == current.Fingerprint ||
            saved is null && document.Revision == 0 && document.MaximumTasks == 10 && document.Tasks.IsEmpty)
            return document;
        return document with
        {
            Revision = Derived(current.Fingerprint),
            Tasks = [.. document.Tasks.Select(task => saved?.Tasks.GetValueOrDefault(task.Id) == current.Tasks[task.Id]
                ? task : task with { Revision = Derived(current.Tasks[task.Id]) })]
        };
    }

    private static ulong Hash<T>(T value) => ConfigFingerprint.Hash(RuntimeDocumentFile.Encode(value));
    private static long Derived(string fingerprint) => (1L << 51) |
        (long)(Convert.ToUInt64(fingerprint, 16) & ((1UL << 51) - 1));
}
