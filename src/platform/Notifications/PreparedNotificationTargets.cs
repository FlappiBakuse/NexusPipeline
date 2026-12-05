using System.Collections.Immutable;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Notifications;

[SupportedOSPlatform("windows")]
internal sealed class PreparedNotificationTargets : IDisposable
{
    private readonly List<IDisposable> _held = [];
    internal NotificationCatalogSnapshot Catalog { get; private set; } = null!;
    internal ImmutableArray<NotificationWorkTarget> Targets { get; private set; }

    internal static PreparedNotificationTargets Capture(RuntimeInstance instance, NexusStateDatabase database, IReadOnlyList<Guid> ids)
    {
        var result = new PreparedNotificationTargets();
        try
        {
            using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
            using (var transaction = DatabaseConnections.BeginRead(connection))
            {
                var config = NotificationConfigDocument.Read(connection, transaction);
                result.Catalog = new NotificationCatalogCodec(instance).Persist(config.Catalog());
                var targets = ImmutableArray.CreateBuilder<NotificationWorkTarget>();
                foreach (var id in ids)
                {
                    var task = result.Catalog.Catalog.Tasks.SingleOrDefault(item => item.Id == id);
                    var entry = result.Catalog.Document.Tasks.SingleOrDefault(item => item.TaskId == id);
                    var fields = ImmutableArray.CreateBuilder<NotificationDeliverySecret>();
                    foreach (var field in Enum.GetValues<NotificationSecretField>())
                        {
                            if (task?.IsEnabled != true) break;
                            var reference = SecretFieldRows.ReadField(connection, transaction, SecretFieldKey.NotificationTask(instance.InstanceId, id, field));
                            config.RequireSecret(id, field, reference.SecretId);
                            fields.Add(new(field, reference, reference.SecretId is { } secret ? SecretFieldStore.ReadPayload(connection, transaction, secret, false) : null));
                        }
                    targets.Add(new(id, task is null ? "missing" : task.IsEnabled ? "queued" : "disabled", entry, fields.ToImmutable()));
                }
                result.Targets = targets.ToImmutable(); transaction.Commit();
            }
            var files = new SecretPayloadFiles(instance, new UserSecretProtector());
            foreach (var payload in result.Targets.SelectMany(item => item.Secrets).Select(item => item.Payload).OfType<SecretPayloadIdentity>().Distinct())
                result._held.Add(files.HoldVerified(payload, false));
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    internal void RequireCurrent(SqliteConnection connection, SqliteTransaction transaction)
    {
        var config = NotificationConfigDocument.Read(connection, transaction);
        config.RequireCatalog(Catalog.Catalog);
        foreach (var target in Targets)
            foreach (var field in target.Secrets)
            {
                config.RequireSecret(target.TaskId, field.Field, field.Reference.SecretId);
                SecretFieldRows.RequireReference(connection, transaction, SecretFieldKey.NotificationTask(Catalog.Document.InstanceId, target.TaskId, field.Field), field.Reference);
                NotificationDeliveryRows.RequirePayload(connection, transaction, field, allowRetired: false);
            }
    }

    public void Dispose() { foreach (var held in _held) held.Dispose(); _held.Clear(); }
}
