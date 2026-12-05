using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Notifications;

[SupportedOSPlatform("windows")]
internal sealed class PreparedTaskTest : IDisposable
{
    private readonly List<IDisposable> _held;
    private readonly NotificationCatalogSnapshot _catalog;
    internal TaskTestSnapshot Source { get; }
    internal NotificationDeliverySnapshot Delivery { get; }
    private bool _disposed;

    private PreparedTaskTest(TaskTestSnapshot source, NotificationDeliverySnapshot delivery,
        NotificationCatalogSnapshot catalog, List<IDisposable> held)
    { Source = source; Delivery = delivery; _catalog = catalog; _held = held; }

    internal static PreparedTaskTest Capture(RuntimeInstance instance, NexusStateDatabase database,
        Guid operation, string subject, long catalogRevision, Guid taskId, long taskRevision)
    {
        _ = TaskTestCodec.Identity(operation, subject, catalogRevision, taskId, taskRevision);
        var held = new List<IDisposable>();
        try
        {
            NotificationCatalogSnapshot catalog;
            ImmutableArray<NotificationDeliverySecret> secrets;
            using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
            using (var transaction = DatabaseConnections.BeginRead(connection))
            {
                var config = NotificationConfigDocument.Read(connection, transaction);
                if (config.Revision != catalogRevision) throw new NotificationTaskException("notification_revision_conflict");
                catalog = new NotificationCatalogCodec(instance).Persist(config.Catalog());
                var task = catalog.Catalog.Tasks.SingleOrDefault(task => task.Id == taskId) ?? throw new NotificationTaskException("notification_task_missing");
                if (task.Revision != taskRevision) throw new NotificationTaskException("notification_revision_conflict");
                var fields = ImmutableArray.CreateBuilder<NotificationDeliverySecret>();
                foreach (var field in Enum.GetValues<NotificationSecretField>())
                {
                    var reference = SecretFieldRows.ReadField(connection, transaction, SecretFieldKey.NotificationTask(instance.InstanceId, taskId, field));
                    config.RequireSecret(taskId, field, reference.SecretId);
                    fields.Add(new(field, reference, reference.SecretId is { } id ? SecretFieldStore.ReadPayload(connection, transaction, id, false) : null));
                }
                secrets = fields.ToImmutable(); transaction.Commit();
            }
            var files = new SecretPayloadFiles(instance, new UserSecretProtector());
            foreach (var field in secrets) if (field.Payload is { } payload) held.Add(files.HoldVerified(payload, false));
            var codec = new TaskTestCodec(instance, database);
            var source = codec.Persist(new(TaskTestCodec.Format, 1, instance.InstanceId, operation, subject,
                catalogRevision, catalog.Reference, catalog.Document.Tasks.Single(task => task.TaskId == taskId), secrets));
            var delivery = new NotificationDeliveryCodec(instance).Prepare(codec.Delivery(source));
            return new(source, delivery, catalog, held);
        }
        catch { foreach (var item in held) item.Dispose(); throw; }
    }

    internal void AcceptInside(SqliteConnection connection, SqliteTransaction transaction, DateTimeOffset created, Guid generation)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var source = Source.Document;
        var config = NotificationConfigDocument.Read(connection, transaction);
        config.RequireCatalog(_catalog.Catalog);
        foreach (var field in source.Secrets)
        {
            config.RequireSecret(source.Task.TaskId, field.Field, field.Reference.SecretId);
            SecretFieldRows.RequireReference(connection, transaction, SecretFieldKey.NotificationTask(source.InstanceId, source.Task.TaskId, field.Field), field.Reference);
            NotificationDeliveryRows.RequirePayload(connection, transaction, field, allowRetired: false);
        }
        TaskTestRows.InsertInside(connection, transaction, Source, created);
        NotificationDeliveryRows.AcceptExplicitInside(connection, transaction, Delivery, created, generation, default);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var item in _held) item.Dispose();
        _held.Clear();
    }
}

internal sealed class TaskTestCodec(RuntimeInstance instance, NexusStateDatabase database)
{
    internal const string Format = "nexus.notification.saved-task-test";
    internal const string OperationKind = "notification.saved-test";
    internal const string Title = "NexusPipeline saved notification test";
    internal const string Body = "NexusPipeline is testing this saved notification task. No execution result is changed.";

    internal static OperationIdentity Identity(Guid operation, string subject, long catalogRevision, Guid task, long taskRevision)
    {
        if (operation == Guid.Empty || task == Guid.Empty || catalogRevision < 1 || taskRevision < 1 ||
            catalogRevision > 9007199254740991 || taskRevision > 9007199254740991 ||
            string.IsNullOrWhiteSpace(subject) || subject.Contains('\0') || Encoding.UTF8.GetByteCount(subject) > 1024)
            throw Invalid();
        var digest = SHA256.HashData(NotificationCatalogCodec.Encode(new { catalogRevision, task, taskRevision }));
        return new(operation, subject, Convert.ToHexStringLower(digest), OperationKind);
    }

    internal static OperationIdentity Identity(TaskTestDocument source) =>
        Identity(source.OperationId, source.SubjectId, source.ExpectedCatalogRevision, source.Task.TaskId, source.Task.Revision);

    internal TaskTestSnapshot Persist(TaskTestDocument document)
    {
        Require(document);
        return new(document, new NotificationCatalogCodec(instance).PersistPlan(NotificationCatalogCodec.Encode(document)));
    }

    internal TaskTestSnapshot Read(BlobReference reference, SqliteConnection connection, SqliteTransaction transaction)
    {
        var document = new NotificationCatalogCodec(instance).ReadDocument<TaskTestDocument>(reference);
        Require(document);
        var result = new TaskTestSnapshot(document, reference);
        TaskTestRows.RequireSaved(connection, transaction, result);
        var catalog = new NotificationCatalogCodec(instance).Read(document.Catalog);
        if (catalog.Catalog.Revision != document.ExpectedCatalogRevision || !catalog.Document.Tasks.Contains(document.Task))
            throw Invalid();
        foreach (var field in document.Secrets)
        {
            NotificationDeliveryRows.RequirePayload(connection, transaction, field, allowRetired: true);
            NotificationCatalogRows.RequireFieldProvenance(connection, transaction, instance.InstanceId,
                document.Task.TaskId, NexusPipeline.Core.Secrets.NotificationSecretFields.Name(field.Field),
                field.Reference, document.ExpectedCatalogRevision);
        }
        return result;
    }

    internal NotificationDeliveryDocument Delivery(TaskTestSnapshot source)
    {
        var document = source.Document;
        return new("nexus.notification.delivery", 1, instance.InstanceId, DeliveryId(document),
            document.OperationId, document.SubjectId, new("savedTaskTest", null, source.Reference),
            document.Catalog, document.ExpectedCatalogRevision, document.Task, Title, Body, document.Secrets, null, null, default);
    }

    internal static Guid DeliveryId(TaskTestDocument source) =>
        ReceiptRouteCodec.DeliveryId(source.OperationId, 0, source.Task.TaskId);

    private void Require(TaskTestDocument document)
    {
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot ||
            document.Format != Format || document.Version != 1 || document.InstanceId != instance.InstanceId ||
            document.Task is null) throw Invalid();
        _ = Identity(document);
        NotificationCatalogCodec.RequirePlan(document.Catalog);
        NotificationCatalogCodec.RequirePlan(document.Task.Definition);
        NotificationDeliveryCodec.RequireSecrets(document.Secrets);
    }

    internal static IOException Invalid() => new("notification_saved_test_unbound");
}
