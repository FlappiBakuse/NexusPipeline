using System.Collections.Immutable;
using System.Text.Json;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage.Notifications;

internal sealed class NotificationCatalogCodec(RuntimeInstance instance, ContractReader contracts, NotificationHistoryPlans? history = null)
{
    private ImmutableBlobStore? _blobs;
    private ImmutableBlobStore Blobs => _blobs ??= new(instance, contracts);

    internal BlobReference PersistPlan(byte[] bytes)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var access = NotificationPlanAccess.Current(instance);
        if (access?.Draft is { } draft) return draft.Persist(bytes);
        var reference = NotificationPlanSegment.ReferenceFor(bytes);
        if (reference != EmptyPlan(instance.InstanceId).Reference) throw new IOException("notification_plan_draft_missing");
        _ = ReadDocument<NotificationCatalogDocument>(reference);
        return reference;
    }

    internal static NotificationPlanRecord EmptyPlan(Guid instanceId)
    {
        var bytes = Encode(new NotificationCatalogDocument("nexus.notification.catalog", 1, instanceId, 0, 10, []));
        return new(NotificationPlanSegment.ReferenceFor(bytes), bytes);
    }

    internal NotificationCatalogSnapshot Persist(NotificationTaskCatalog catalog, NotificationCatalogSnapshot? previous = null)
    {
        NotificationTaskPolicy.Validate(catalog);
        var retained = previous?.Catalog.Tasks.Zip(previous.Document.Tasks)
            .ToDictionary(item => item.First.Id);
        var entries = catalog.Tasks.Select(task =>
            retained is not null && retained.TryGetValue(task.Id, out var entry) && ReferenceEquals(task, entry.First)
                ? entry.Second : new NotificationCatalogEntry(task.Id, task.Revision,
                    PersistPlan(Encode(new NotificationTaskDocument("nexus.notification.task", 1, instance.InstanceId, task)))))
            .ToImmutableArray();
        var document = new NotificationCatalogDocument("nexus.notification.catalog", 1, instance.InstanceId,
            catalog.Revision, catalog.MaximumTasks, entries);
        var reference = PersistPlan(Encode(document));
        return Read(reference);
    }

    internal NotificationCatalogSnapshot Read(BlobReference reference, List<IDisposable>? held = null)
    {
        using var access = OperatingSystem.IsWindows() && NotificationPlanAccess.Current(instance) is null
            ? NotificationPlanAccess.Open(instance, contracts, DatabaseLayout.RuntimePath(instance)) : null;
        var document = ReadDocument<NotificationCatalogDocument>(reference, held);
        if (document.Format != "nexus.notification.catalog" || document.Version != 1 || document.InstanceId != instance.InstanceId ||
            document.Tasks.IsDefault || document.Tasks.Length > 99 || document.Tasks.Select(item => item.TaskId).Distinct().Count() != document.Tasks.Length)
            throw new IOException("notification_catalog_document_invalid");
        var tasks = document.Tasks.Select(entry =>
        {
            var saved = ReadDocument<NotificationTaskDocument>(entry.Definition, held);
            if (saved.Format != "nexus.notification.task" || saved.Version != 1 || saved.InstanceId != instance.InstanceId ||
                saved.Task is null || saved.Task.Id != entry.TaskId || saved.Task.Revision != entry.Revision)
                throw new IOException("notification_task_reference_unbound");
            return saved.Task;
        }).ToImmutableArray();
        var catalog = new NotificationTaskCatalog(document.Revision, document.MaximumTasks, tasks);
        NotificationTaskPolicy.Validate(catalog);
        return new(catalog, document, reference);
    }

    internal void RequirePublishedCursor(Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction transaction, NotificationCatalogSnapshot catalog)
    {
        if (catalog.Catalog.Revision == 0)
        {
            if (catalog.Catalog.MaximumTasks != 10 || catalog.Catalog.Tasks.Length != 0)
                throw new IOException("notification_catalog_initial_invalid");
            return;
        }
        var publication = new NotificationPublicationCodec(instance, contracts).Read(
            NotificationCatalogRows.ReadPublishedReference(connection, transaction, catalog.Catalog.Revision), snapshot: transaction);
        if (publication.After.Reference != catalog.Reference || publication.After.Catalog.Revision != catalog.Catalog.Revision)
            throw new IOException("notification_delivery_catalog_unbound");
    }

    internal T ReadDocument<T>(BlobReference reference, List<IDisposable>? held = null) where T : class
    {
        RequirePlan(reference);
        if (IsCatalogPlan<T>())
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            using var reader = NotificationPlanAccess.Current(instance) is null ? NotificationPlanAccess.Open(instance, contracts,
                DatabaseLayout.RuntimePath(instance)) : null;
            var access = NotificationPlanAccess.Current(instance)!;
            var bytes = access.Read(reference, held);
            return history is null ? Decode<T>(bytes) : history.Read<T>(reference, bytes);
        }
        var input = Blobs.OpenVerified(reference);
        var retained = false;
        try
        {
            var document = BlobReadStream.ReadEvidence(input, () =>
            {
                var bytes = new byte[checked((int)input.Length)]; input.ReadExactly(bytes);
                return Decode<T>(bytes);
            });
            held?.Add(input);
            retained = held is not null;
            return document;
        }
        finally
        {
            if (!retained) input.Dispose();
        }
    }

    private static bool IsCatalogPlan<T>() => typeof(T) == typeof(NotificationPublicationDocument) ||
        typeof(T) == typeof(NotificationCatalogDocument) || typeof(T) == typeof(NotificationTaskDocument);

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
    private sealed record RequiredShape(ImmutableArray<RequiredMember> Members, RequiredShape? Item = null)
    {
        internal static RequiredShape Create(Type type)
        {
            if (type == typeof(string) || type == typeof(Guid) || type.IsPrimitive || type.IsEnum || type == typeof(decimal)) return new([]);
            if (Nullable.GetUnderlyingType(type) is { } underlying) return Create(underlying);
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(ImmutableArray<>))
                return new([], Create(type.GenericTypeArguments[0]));
            return new(type.GetProperties(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public)
                .Where(property => property.CanRead && property.GetIndexParameters().Length == 0)
                .Select(property => new RequiredMember(JsonNamingPolicy.CamelCase.ConvertName(property.Name), Create(property.PropertyType)))
                .ToImmutableArray());
        }
    }
}
