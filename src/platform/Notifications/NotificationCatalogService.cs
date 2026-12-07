using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Notifications;

public sealed record NotificationSecretEdit(NotificationSecretField Field, long ExpectedRevision,
    SecretDisposition Disposition, SecretValue? Value);

internal static class NotificationReadiness
{
    internal static bool Configured(NotificationTaskDefinition task, Func<NotificationSecretField, bool> hasSecret)
    {
        var config = task.Configuration;
        return task.Kind switch
        {
            NotificationTaskKind.Smtp => !string.IsNullOrWhiteSpace(config.SmtpHost) && !string.IsNullOrWhiteSpace(config.SmtpUser) &&
                !string.IsNullOrWhiteSpace(config.SmtpTo) && hasSecret(NotificationSecretField.SmtpPassword),
            NotificationTaskKind.Webhook => hasSecret(NotificationSecretField.WebhookUrl) &&
                (config.WebhookKind != NotificationWebhookKind.Generic || !string.IsNullOrWhiteSpace(config.WebhookTemplate)),
            _ => false
        };
    }
}

[SupportedOSPlatform("windows")]
public sealed class NotificationCatalogService(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
    ResourceLeaseManager resources, ISecretPreparationObserver? observer)
{
    private readonly SecretOperationFlights _flights = new();
    private static readonly ResourceClaim[] Claims = [new("notifications:catalog", ResourceClaimMode.Mutation),
        new("secrets:fields", ResourceClaimMode.Mutation)];
    private sealed record CatalogResult(Guid? TaskId, NotificationTaskCatalog Catalog, NotificationConfigVersion Version);

    public NotificationTaskCatalog Read()
    {
        lease.VerifyHeld(instance);
        return NotificationConfigDocument.Read(instance).Catalog();
    }

    public NotificationTargetCatalog ReadTargets()
    {
        lease.VerifyHeld(instance);
        using var connection = database.Open();
        using var transaction = DatabaseConnections.BeginRead(connection);
        var document = NotificationConfigDocument.Read(connection, transaction);
        var saved = document.Catalog();
        return new(saved.Revision, saved.Tasks.Select(task => new NotificationTargetState(task.Id, task.Revision,
            task.Name, task.IsEnabled, NotificationReadiness.Configured(task, field => document.SecretId(task.Id, field) is { } secret &&
                SecretFieldRows.ReadField(connection, transaction, SecretFieldKey.NotificationTask(instance.InstanceId, task.Id, field)).SecretId == secret),
            task.Kind)).ToImmutableArray());
    }

    public ValueTask<NotificationTaskCatalog> SaveAsync(Guid operationId, string subject, long expectedCatalogRevision, Guid taskId,
        long expectedTaskRevision, NotificationTaskInput input, IReadOnlyList<NotificationSecretEdit> secrets, CancellationToken cancellationToken) =>
        ApplyAsync(operationId, subject, "notification.task.save", new { expectedCatalogRevision, taskId, expectedTaskRevision, input },
            taskId, expectedTaskRevision == 0, secrets, before => NotificationTaskPolicy.Save(before, expectedCatalogRevision, taskId, expectedTaskRevision, input),
            cancellationToken);

    public ValueTask<NotificationTaskCatalog> DeleteAsync(Guid operationId, string subject, long expectedCatalogRevision, Guid taskId,
        long expectedTaskRevision, CancellationToken cancellationToken) =>
        ApplyAsync(operationId, subject, "notification.task.delete", new { expectedCatalogRevision, taskId, expectedTaskRevision },
            taskId, false, [], before => NotificationTaskPolicy.Remove(before, expectedCatalogRevision, taskId, expectedTaskRevision), cancellationToken);

    public ValueTask<NotificationTaskCatalog> ReorderAsync(Guid operationId, string subject, long expectedCatalogRevision,
        IReadOnlyList<Guid> order, CancellationToken cancellationToken) =>
        ApplyAsync(operationId, subject, "notification.catalog.reorder", new { expectedCatalogRevision, order }, null, false, [],
            before => NotificationTaskPolicy.Reorder(before, expectedCatalogRevision, order.ToImmutableArray()), cancellationToken);

    public ValueTask<NotificationTaskCatalog> SetMaximumAsync(Guid operationId, string subject, long expectedCatalogRevision,
        int maximum, CancellationToken cancellationToken) =>
        ApplyAsync(operationId, subject, "notification.catalog.limit", new { expectedCatalogRevision, maximum }, null, false, [],
            before => NotificationTaskPolicy.SetLimit(before, expectedCatalogRevision, maximum), cancellationToken);

    private async ValueTask<NotificationTaskCatalog> ApplyAsync(Guid id, string subject, string kind, object request, Guid? taskId,
        bool creating, IReadOnlyList<NotificationSecretEdit> edits, Func<NotificationTaskCatalog, NotificationTaskCatalog> apply,
        CancellationToken cancellationToken)
    {
        lease.VerifyHeld(instance);
        if (edits.Count > 5 || edits.Select(edit => edit.Field).Distinct().Count() != edits.Count ||
            edits.Any(edit => !Enum.IsDefined(edit.Field) || !Enum.IsDefined(edit.Disposition) ||
                edit.ExpectedRevision is < 0 or > SecretFieldReference.MaximumRevision ||
                (edit.Disposition == SecretDisposition.Set) != (edit.Value is not null)))
            throw new ArgumentException("notification_secret_edit_invalid");
        using var flight = await _flights.EnterAsync(id, cancellationToken).ConfigureAwait(false);
        var identity = RequestIdentity(id, subject, kind, request, taskId, edits);
        using (var connection = database.Open())
            if (ReadReplay(connection, null, identity) is { } replay) return replay;
        var admission = resources.TryAcquire(id, Claims);
        using var root = admission.Lease ?? throw new InvalidOperationException(admission.Denial == ResourceLeaseDenial.Conflict
            ? "notification_resource_conflict" : "notification_host_unavailable");
        return lease.PublishExecution(() => database.Write((connection, transaction) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!OperationRows.Accept(connection, transaction, identity, DateTimeOffset.UtcNow).IsNew)
                return ReadReplay(connection, transaction, identity) ?? throw new IOException("notification_original_result_missing");
            var current = NotificationConfigDocument.Read(connection, transaction);
            if (creating)
            {
                using var retired = DatabaseConnections.Command(connection, transaction,
                    "SELECT 1 FROM operation_deduplication d JOIN operations o USING(operation_id) " +
                    "WHERE o.operation_kind='notification.task.save' AND json_extract(d.receipt_json,'$.taskId')=$0 LIMIT 1;",
                    taskId!.Value.ToString("D"));
                if (retired.ExecuteScalar() is not null) throw new IOException("notification_task_id_retired");
            }
            var next = apply(current.Catalog());
            if (taskId is { } task) ApplySecrets(connection, transaction, id, task, current, edits, kind == "notification.task.delete");
            var document = current.PrepareInside(instance, connection, transaction, id, next);
            var saved = new CatalogResult(taskId, next, NotificationConfigVersion.Describe(document));
            DatabaseConnections.Execute(connection, transaction, "INSERT INTO operation_deduplication VALUES($0,$1,$2,$3);",
                subject, id, identity.RequestDigest, JsonSerializer.Serialize(saved, RuntimeDocumentFile.Json));
            DatabaseConnections.Execute(connection, transaction, "UPDATE operations SET status='completed' WHERE operation_id=$0;", id);
            return next;
        }, durable: true));
    }

    private OperationIdentity RequestIdentity(Guid id, string subject, string kind, object request, Guid? task,
        IReadOnlyList<NotificationSecretEdit> edits)
    {
        using var connection = database.Open();
        var fields = edits.OrderBy(edit => edit.Field).Select(edit =>
        {
            var child = SecretFieldStore.Identity(ChildId(id, edit.Field), SecretFieldKey.NotificationTask(instance.InstanceId, task!.Value, edit.Field),
                edit.ExpectedRevision, edit.Disposition);
            var proof = edit.Value is null ? null : CredentialIdentity.Compute(instance, connection, child, edit.Value);
            return new { edit.Field, edit.ExpectedRevision, edit.Disposition, Proof = proof };
        }).ToArray();
        return new(id, subject, Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(new { request, fields }, null))), kind);
    }

    private void ApplySecrets(SqliteConnection connection, SqliteTransaction transaction, Guid operation, Guid task,
        NotificationConfigDocument current, IReadOnlyList<NotificationSecretEdit> edits, bool deleting)
    {
        var files = new SecretPayloadFiles(instance, new());
        var saved = SecretFieldRows.ReadNotificationFields(connection, transaction, instance.InstanceId, task);
        foreach (var field in Enum.GetValues<NotificationSecretField>())
        {
            var edit = edits.SingleOrDefault(item => item.Field == field);
            var before = saved.GetValueOrDefault(field) ?? new(0, null);
            current.RequireSecret(task, field, before.SecretId);
            if (edit is not null && edit.ExpectedRevision != before.Revision) throw new InvalidOperationException("secret_revision_conflict");
            if (edit is null && !deleting || edit?.Disposition == SecretDisposition.Keep) continue;
            var disposition = deleting ? SecretDisposition.Clear : edit!.Disposition;
            var key = SecretFieldKey.NotificationTask(instance.InstanceId, task, field);
            var child = SecretFieldStore.Identity(ChildId(operation, field), key, before.Revision, disposition);
            using var staged = edit?.Value is { } value ? files.WriteCandidate(key, value) : null;
            if (staged is not null) observer?.Reached(SecretPreparationPoint.CiphertextFlushed, child.OperationId);
            var next = SecretMutationPolicy.Apply(before, before.Revision, disposition, staged?.Identity.SecretId);
            if (!OperationRows.Accept(connection, transaction, child, DateTimeOffset.UtcNow).IsNew) throw new OperationConflictException();
            var proof = edit?.Value is { } material ? CredentialIdentity.Compute(instance, connection, child, material, transaction) : null;
            SecretFieldStore.WriteResult(connection, transaction, child, key, next, null, staged is not null, proof);
        }
    }

    private static NotificationTaskCatalog? ReadReplay(SqliteConnection connection, SqliteTransaction? transaction, OperationIdentity operation)
    {
        if (OperationRows.ReadExisting(connection, transaction, operation) is null) return null;
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT receipt_json FROM operation_deduplication WHERE operation_id=$0;", operation.OperationId.ToString("D"));
        return command.ExecuteScalar() is string json
            ? (JsonSerializer.Deserialize<CatalogResult>(json, RuntimeDocumentFile.Json) ??
                throw new IOException("notification_original_result_missing")).Catalog
            : throw new IOException("notification_original_result_missing");
    }

    private static Guid ChildId(Guid id, NotificationSecretField field) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"notification-secret/{id:D}/{NotificationSecretFields.Name(field)}")).AsSpan(0, 16));
}
