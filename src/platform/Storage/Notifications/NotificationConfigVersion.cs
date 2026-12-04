using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Storage.Settings;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage.Notifications;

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
            ? JsonSerializer.Deserialize<NotificationConfigVersion>(value, RuntimeConfigStore.Json) : null;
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

    private static ulong Hash<T>(T value) => ConfigFingerprint.Hash(RuntimeConfigStore.Encode(value));
    private static long Derived(string fingerprint) => (1L << 51) |
        (long)(Convert.ToUInt64(fingerprint, 16) & ((1UL << 51) - 1));
}
