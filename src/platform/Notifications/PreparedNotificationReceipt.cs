using System.Collections.Immutable;
using System.Runtime.Versioning;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Notifications;

[SupportedOSPlatform("windows")]
internal sealed class PreparedNotificationReceipt : IDisposable
{
    private readonly List<IDisposable> _held;
    private bool _disposed;
    private readonly NotificationCatalogSnapshot _catalog;
    internal NotificationReceiptSnapshot Snapshot { get; }

    private PreparedNotificationReceipt(NotificationReceiptSnapshot snapshot, NotificationCatalogSnapshot catalog, List<IDisposable> held)
    {
        Snapshot = snapshot; _catalog = catalog; _held = held;
    }

    internal static PreparedNotificationReceipt Capture(RuntimeInstance instance, NexusStateDatabase database,
        ContractReader contracts, ExecutionNotificationSource source)
    {
        var blobs = new RuntimePayloadStore(instance, contracts);
        var held = new List<IDisposable>();
        try
        {
            NexusPipeline.Core.Records.RecordAsset? screenshot;
            HostLocale locale;
            var config = NotificationConfigDocument.Read(instance);
            var catalog = new NotificationCatalogCodec(instance).Persist(config.Catalog());
            held.Add(blobs.OpenVerified(source.TotalPlan)); held.Add(blobs.OpenVerified(source.DefinitionBundle));
            var selected = source.Routes.SelectMany(route => route.Selection.TaskIds).ToHashSet();
            var tasks = ImmutableArray.CreateBuilder<ReceiptTaskSecrets>();
            var files = new SecretPayloadFiles(instance, new UserSecretProtector());
            using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
            using (var transaction = DatabaseConnections.BeginRead(connection))
            {
                NotificationConfigDocument.Read(connection, transaction).RequireCatalog(catalog.Catalog);
                foreach (var task in catalog.Catalog.Tasks.Where(task => task.IsEnabled && selected.Contains(task.Id))
                    .OrderBy(task => task.Id.ToString("D"), StringComparer.Ordinal))
                {
                    var fields = ImmutableArray.CreateBuilder<NotificationDeliverySecret>();
                    foreach (var field in Enum.GetValues<NotificationSecretField>())
                    {
                        var reference = SecretFieldRows.ReadField(connection, transaction,
                            SecretFieldKey.NotificationTask(instance.InstanceId, task.Id, field));
                        config.RequireSecret(task.Id, field, reference.SecretId);
                        var payload = reference.SecretId is { } id ? SecretFieldStore.ReadPayload(connection, transaction, id, false) : null;
                        fields.Add(new(field, reference, payload));
                    }
                    tasks.Add(new(task.Id, fields.ToImmutable()));
                }
                screenshot = NotificationReceiptAssets.ReadPublished(connection, transaction, source.Receipt.Facts.RunId);
                locale = HostSettingsRows.ReadCurrent(connection, transaction).Values.Locale;
                transaction.Commit();
            }
            foreach (var payload in tasks.SelectMany(task => task.Secrets).Select(field => field.Payload).OfType<SecretPayloadIdentity>().Distinct())
                held.Add(files.HoldVerified(payload, false));
            if (NotificationAttachment.Open(instance, screenshot) is { } attachment) held.Add(attachment);
            var snapshot = new NotificationReceiptCodec(instance, database, contracts).Persist(source, catalog, tasks.ToImmutable(), screenshot, locale);
            return new(snapshot, catalog, held);
        }
        catch { foreach (var item in held) item.Dispose(); throw; }
    }

    internal BlobReference Accept(NexusStateDatabase database, InstanceLease lease)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (database.InstanceId != Snapshot.Document.InstanceId || lease.Instance.InstanceId != database.InstanceId ||
            database.RuntimeRoot != lease.Instance.RuntimeRoot ||
            !StringComparer.OrdinalIgnoreCase.Equals(database.DatabasePath, DatabaseLayout.RuntimePath(database.RuntimeRoot))) throw NotificationReceiptCodec.Invalid();
        return lease.PublishExecution(() => database.Write((connection, transaction) =>
        {
            if (NotificationReceiptRows.Find(connection, transaction, Snapshot.Document.Receipt.Facts.AttemptId) is { } prior) return prior;
            var config = NotificationConfigDocument.Read(connection, transaction);
            config.RequireCatalog(_catalog.Catalog);
            foreach (var task in Snapshot.Document.Tasks)
                foreach (var field in task.Secrets)
                    config.RequireSecret(task.TaskId, field.Field, field.Reference.SecretId);
            return NotificationReceiptRows.AcceptInside(connection, transaction, Snapshot, DateTimeOffset.UtcNow);
        }, false));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var item in _held) item.Dispose();
        _held.Clear();
    }
}
