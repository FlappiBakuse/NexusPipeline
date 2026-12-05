using System.Collections.Immutable;
using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Notifications;

internal sealed class NotificationCatalogCodec(RuntimeInstance instance)
{
    internal static BlobReference InputReference(byte[] bytes)
    {
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return new($"blobs/plans/{digest}.json", bytes.Length, digest);
    }

    internal BlobReference PersistPlan(byte[] bytes)
    {
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: false);
        return StoreInput(connection, null, bytes);
    }

    internal NotificationCatalogSnapshot Persist(NotificationTaskCatalog catalog)
    {
        var snapshot = Describe(instance.InstanceId, catalog);
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: false);
        using var transaction = connection.BeginTransaction();
        foreach (var task in catalog.Tasks)
            StoreInput(connection, transaction, TaskBytes(instance.InstanceId, task));
        StoreInput(connection, transaction, Encode(snapshot.Document));
        transaction.Commit();
        return snapshot;
    }

    internal static NotificationCatalogSnapshot Describe(Guid instanceId, NotificationTaskCatalog catalog)
    {
        NotificationTaskPolicy.Validate(catalog);
        var entries = catalog.Tasks.Select(task =>
            new NotificationCatalogEntry(task.Id, task.Revision, InputReference(TaskBytes(instanceId, task)))).ToImmutableArray();
        var document = new NotificationCatalogDocument("nexus.notification.catalog", 1, instanceId,
            catalog.Revision, catalog.MaximumTasks, entries);
        return new(catalog, document, InputReference(Encode(document)));
    }

    internal NotificationCatalogSnapshot Read(BlobReference reference)
    {
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        var document = ReadInput<NotificationCatalogDocument>(connection, transaction, reference);
        if (document.Format != "nexus.notification.catalog" || document.Version != 1 || document.InstanceId != instance.InstanceId ||
            document.Tasks.IsDefault || document.Tasks.Length > 99 || document.Tasks.Select(item => item.TaskId).Distinct().Count() != document.Tasks.Length)
            throw new IOException("notification_catalog_document_invalid");
        var tasks = document.Tasks.Select(entry =>
        {
            var saved = ReadInput<NotificationTaskDocument>(connection, transaction, entry.Definition);
            if (saved.Format != "nexus.notification.task" || saved.Version != 1 || saved.InstanceId != instance.InstanceId ||
                saved.Task is null || saved.Task.Id != entry.TaskId || saved.Task.Revision != entry.Revision)
                throw new IOException("notification_task_reference_unbound");
            return saved.Task;
        }).ToImmutableArray();
        var catalog = new NotificationTaskCatalog(document.Revision, document.MaximumTasks, tasks);
        NotificationTaskPolicy.Validate(catalog);
        transaction.Commit();
        return new(catalog, document, reference);
    }

    private static byte[] TaskBytes(Guid instanceId, NotificationTaskDefinition task) =>
        Encode(new NotificationTaskDocument("nexus.notification.task", 1, instanceId, task));

    private static BlobReference StoreInput(SqliteConnection connection, SqliteTransaction? transaction, byte[] bytes)
    {
        var reference = InputReference(bytes);
        using var insert = DatabaseConnections.Command(connection, transaction, """
            INSERT INTO notification_inputs(sha256,content) VALUES($0,$1) ON CONFLICT(sha256) DO NOTHING;
            """, reference.Sha256, bytes);
        insert.ExecuteNonQuery();
        return reference;
    }

    private static T ReadInput<T>(SqliteConnection connection, SqliteTransaction? transaction, BlobReference reference) where T : class
        => Decode<T>(ReadBytes(connection, transaction, reference));

    private static byte[] ReadBytes(SqliteConnection connection, SqliteTransaction? transaction, BlobReference reference)
    {
        RequirePlan(reference);
        using var read = DatabaseConnections.Command(connection, transaction,
            "SELECT content FROM notification_inputs WHERE sha256=$0;", reference.Sha256);
        if (read.ExecuteScalar() is not byte[] bytes || InputReference(bytes) != reference)
            throw new IOException("notification_input_unverified");
        return bytes;
    }

    internal T ReadDocument<T>(BlobReference reference) where T : class
    {
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        return ReadInput<T>(connection, null, reference);
    }

    internal string? ReadFormat(BlobReference reference)
    {
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        using var document = StrictJson.Parse(ReadBytes(connection, null, reference));
        return document.RootElement.GetProperty("format").GetString();
    }

    internal static T Decode<T>(ReadOnlyMemory<byte> bytes)
    {
        using var parsed = StrictJson.Parse(bytes);
        RequireRequiredMembers(parsed.RootElement, RequiredMembers<T>.Shape);
        return JsonSerializer.Deserialize<T>(bytes.Span, StoredPlanFormat.Options) ?? throw new JsonException("notification_document_missing");
    }

    internal static byte[] Encode<T>(T document)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, StoredPlanFormat.Options);
        using var parsed = StrictJson.Parse(bytes);
        return bytes;
    }

    internal static void RequirePlan(BlobReference reference)
    {
        if (!StoredPlanFormat.IsReference(reference))
            throw new IOException("notification_plan_reference_invalid");
    }

    private static void RequireRequiredMembers(JsonElement element, RequiredShape shape)
    {
        // Absent false/zero members must not acquire authority in persisted documents.
        if (element.ValueKind == JsonValueKind.Null) return;
        if (shape.Item is { } itemShape)
        {
            foreach (var item in element.EnumerateArray()) RequireRequiredMembers(item, itemShape);
            return;
        }
        foreach (var member in shape.Members)
        {
            if (!element.TryGetProperty(member.Name, out var value)) throw new JsonException("notification_required_member_missing");
            RequireRequiredMembers(value, member.Shape);
        }
    }

    private static class RequiredMembers<T>
    {
        internal static readonly RequiredShape Shape = RequiredShape.Create(typeof(T));
    }

    private sealed record RequiredMember(string Name, RequiredShape Shape);
    private sealed record RequiredShape(ImmutableArray<RequiredMember> Members, RequiredShape? Item)
    {
        internal static RequiredShape Create(Type type)
        {
            if (type == typeof(string) || type == typeof(Guid) || type.IsPrimitive || type.IsEnum || type == typeof(decimal)) return new([], null);
            if (Nullable.GetUnderlyingType(type) is { } underlying) return Create(underlying);
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ImmutableArray<>))
                return new([], Create(type.GenericTypeArguments[0]));
            return new(type.GetProperties(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)
                .Where(property => property.CanRead && property.GetIndexParameters().Length == 0)
                .Select(property => new RequiredMember(JsonNamingPolicy.CamelCase.ConvertName(property.Name), Create(property.PropertyType)))
                .ToImmutableArray(), null);
        }
    }
}
