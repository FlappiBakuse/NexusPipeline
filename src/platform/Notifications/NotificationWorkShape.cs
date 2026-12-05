using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;
using System.Text.Json.Serialization;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Platform.Notifications;

internal static class NotificationWorkShape
{
    internal static void Require(NotificationWorkDocument document, string format, Guid instanceId)
    {
        if (document.Format != format || document.Version != 1 || document.InstanceId != instanceId || document.OperationId == Guid.Empty ||
            document.AcceptedConsumedMilliseconds < 0 || document.CatalogRevision < 0 || document.CatalogRevision > 9007199254740991 ||
            string.IsNullOrWhiteSpace(document.Title) || document.Title.Contains('\0') || document.Title.Length > 200 ||
            string.IsNullOrWhiteSpace(document.Body) || document.Body.Contains('\0') || document.Body.Length > 4000 ||
            document.Targets.IsDefault || document.Targets.Length is < 1 or > 99 ||
            document.Targets.Any(item => item is null || item.TaskId == Guid.Empty || item.Secrets.IsDefault ||
                item.Disposition is not ("missing" or "disabled" or "queued") || (item.Disposition == "missing") != (item.Task is null)) ||
            document.Targets.Select(item => item.TaskId).Distinct().Count() != document.Targets.Length) throw Invalid();
        NotificationCatalogCodec.RequirePlan(document.Invocation); NotificationCatalogCodec.RequirePlan(document.Begin);
        NotificationCatalogCodec.RequirePlan(document.Catalog);
        foreach (var target in document.Targets) if (target.Task is { } task) NotificationCatalogCodec.RequirePlan(task.Definition);
    }

    internal static void RequireCatalog(RuntimeInstance instance, NotificationWorkDocument document,
        SqliteConnection connection, SqliteTransaction transaction)
    {
        var catalog = new NotificationCatalogCodec(instance).Read(document.Catalog);
        if (catalog.Catalog.Revision != document.CatalogRevision) throw Invalid();
        foreach (var target in document.Targets)
        {
            var task = catalog.Catalog.Tasks.SingleOrDefault(item => item.Id == target.TaskId);
            var expected = task is null ? "missing" : task.IsEnabled ? "queued" : "disabled";
            if (target.Disposition != expected || target.Task != catalog.Document.Tasks.SingleOrDefault(item => item.TaskId == target.TaskId)) throw Invalid();
            if (expected != "queued") { if (!target.Secrets.IsEmpty) throw Invalid(); continue; }
            NotificationDeliveryCodec.RequireSecrets(target.Secrets);
            foreach (var field in target.Secrets)
            {
                NotificationDeliveryRows.RequirePayload(connection, transaction, field, allowRetired: true);
                NotificationCatalogRows.RequireFieldProvenance(connection, transaction, document.InstanceId, target.TaskId,
                    NotificationSecretFields.Name(field.Field), field.Reference, document.CatalogRevision);
            }
        }
    }

    internal static bool HasCompletedOperation(SqliteConnection connection, SqliteTransaction transaction, OperationIdentity operation)
    {
        using var query = DatabaseConnections.Command(connection, transaction, """
            SELECT 1 FROM main.operations WHERE operation_id=$0 AND subject_id=$1 AND request_digest=$2
                AND operation_kind=$3 AND status='completed';
            """, operation.OperationId.ToString("D"), operation.SubjectId, operation.RequestDigest, operation.Kind);
        return query.ExecuteScalar() is not null;
    }

    internal static NotificationDeliveryDocument Delivery(Guid instanceId, NotificationWorkSnapshot source, NotificationWorkTarget target,
        string subject, string kind)
    {
        if (target.Disposition != "queued" || target.Task is null) throw Invalid();
        return new("nexus.notification.delivery", 1, instanceId, NotificationScheduledCodec.DeliveryId(source.Document.OperationId, target.TaskId),
            source.Document.OperationId, subject, new(kind, null, source.Reference), source.Document.Catalog, source.Document.CatalogRevision,
            target.Task, source.Document.Title, source.Document.Body, target.Secrets, null, null, default);
    }

    internal static IOException Invalid() => new("notification_work_source_unbound");
}

internal sealed record NotificationWorkTarget(
    [property: JsonRequired] Guid TaskId,
    [property: JsonRequired] string Disposition,
    [property: JsonRequired] NotificationCatalogEntry? Task,
    [property: JsonRequired] ImmutableArray<NotificationDeliverySecret> Secrets);
internal sealed record NotificationWorkDocument(
    [property: JsonRequired] string Format, [property: JsonRequired] int Version,
    [property: JsonRequired] Guid InstanceId, [property: JsonRequired] Guid OperationId,
    [property: JsonRequired] BlobReference Invocation, [property: JsonRequired] BlobReference Begin,
    [property: JsonRequired] long AcceptedConsumedMilliseconds,
    [property: JsonRequired] BlobReference Catalog, [property: JsonRequired] long CatalogRevision,
    [property: JsonRequired] string Title, [property: JsonRequired] string Body,
    [property: JsonRequired] ImmutableArray<NotificationWorkTarget> Targets);
internal sealed record NotificationWorkSnapshot(NotificationWorkDocument Document, BlobReference Reference);

internal static class NotificationWorkFanout
{
    internal static void Verify(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, NotificationWorkSnapshot source,
        SqliteConnection connection, SqliteTransaction transaction)
    {
        var (table, subject, kind) = source.Document.Format switch
        {
            NotificationManualCodec.Format => ("notification_manual_deliveries", NotificationManualCodec.Subject, "manualInvocation"),
            NotificationScheduledCodec.Format => ("notification_scheduled_deliveries", NotificationScheduledCodec.Subject, "scheduledInvocation"),
            _ => throw NotificationWorkShape.Invalid()
        };
        var targets = source.Document.Targets.Where(item => item.Disposition == "queued")
            .ToDictionary(item => item.TaskId.ToString("D"), StringComparer.Ordinal);
        using var command = NotificationDeliveryRows.Command(connection, transaction,
            $"SELECT m.task_id,m.delivery_operation_id,d.relative_path,d.size_bytes,d.sha256 FROM {DatabaseTables.Name(table)} m JOIN main.notification_deliveries d ON d.operation_id=m.delivery_operation_id WHERE m.operation_id=$0 ORDER BY m.task_id;",
            source.Document.OperationId.ToString("D"));
        var deliveries = new List<(string TaskId, string OperationId, BlobReference Reference)>();
        using (var rows = command.ExecuteReader())
            while (rows.Read())
                deliveries.Add((rows.GetString(0), rows.GetString(1), new(rows.GetString(2), rows.GetInt64(3), rows.GetString(4))));
        if (deliveries.Count != targets.Count) throw NotificationWorkShape.Invalid();
        var evidence = new NotificationDeliveryEvidence(instance, database, contracts);
        foreach (var delivery in deliveries)
        {
            if (!targets.Remove(delivery.TaskId, out var target)) throw NotificationWorkShape.Invalid();
            var saved = evidence.ReadMetadata(delivery.Reference, connection, transaction, null);
            var expected = NotificationWorkShape.Delivery(instance.InstanceId, source, target, subject, kind);
            if (saved.Document.OperationId.ToString("D") != delivery.OperationId ||
                !NotificationCatalogCodec.Encode(saved.Document).AsSpan().SequenceEqual(NotificationCatalogCodec.Encode(expected)))
                throw NotificationWorkShape.Invalid();
        }
    }
}
