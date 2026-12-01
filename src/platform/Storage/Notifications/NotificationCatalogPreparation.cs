using System.Collections.Immutable;
using System.Runtime.Versioning;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Secrets;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage.Notifications;

public sealed record NotificationSecretEdit(NotificationSecretField Field, long ExpectedRevision,
    SecretDisposition Disposition, SecretValue? Value);

internal sealed class PreparedNotificationPublication(NotificationPublicationSnapshot publication,
    ImmutableArray<PreparedSecretPayload> payloads, List<IDisposable> held, NotificationPlanDraft plans) : IDisposable
{
    internal NotificationPublicationSnapshot Publication { get; } = publication;
    internal ImmutableArray<PreparedSecretPayload> Payloads { get; } = payloads;
    internal NotificationPlanDraft Plans { get; } = plans;

    internal void RequireReadablePayloads()
    {
        foreach (var payload in held.OfType<SecretPayloadLease>()) payload.RequireCurrent();
    }

    public void Dispose()
    {
        foreach (var payload in Payloads) payload.Dispose();
        for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose();
        held.Clear();
    }
}

[SupportedOSPlatform("windows")]
internal sealed class NotificationCatalogPreparation(RuntimeInstance instance, StateDatabase database, ContractReader contracts)
{
    internal PreparedNotificationPublication Freeze(ResourceOperationLease root, ResourceLeaseManager resources,
        Guid operationId, string subject, NotificationCatalogRequest request, IReadOnlyList<NotificationSecretEdit> edits)
    {
        RequireEdits(request, edits);
        using var protectedBlobs = BlobReadScope.Hold(instance);
        var held = new List<IDisposable>();
        var payloads = ImmutableArray.CreateBuilder<PreparedSecretPayload>();
        try
        {
            var access = NotificationPlanAccess.Current(instance);
            if (access is null)
            {
                access = NotificationPlanAccess.Open(instance, contracts, database.DatabasePath);
                held.Add(access);
                using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, domains: NotificationPublicationInventory.Domains);
                using var transaction = DatabaseConnections.BeginRead(connection);
                access.ProtectActive(connection, transaction);
                transaction.Commit();
            }
            var plans = access.Draft = new NotificationPlanDraft(access);
            var codec = new NotificationCatalogCodec(instance, contracts);
            NotificationCatalogCursor? cursor;
            using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, domains: NotificationPublicationInventory.Domains))
            {
                cursor = NotificationCatalogRows.ReadCurrent(connection, null);
                RequireExpectedRevision(cursor, request);
                // The catalog may have advanced between history observation and admission of this mutation.
                if (cursor is not null && !access.Retains(cursor.Reference))
                {
                    using var transaction = DatabaseConnections.BeginRead(connection);
                    cursor = NotificationCatalogRows.ReadCurrent(connection, transaction);
                    RequireExpectedRevision(cursor, request);
                    access.ProtectActive(connection, transaction);
                    transaction.Commit();
                }
            }
            var before = codec.Read(cursor?.Reference ?? NotificationCatalogCodec.EmptyPlan(instance.InstanceId).Reference);
            if (cursor is not null && before.Catalog.Revision != cursor.Revision) throw new IOException("notification_catalog_cursor_unbound");
            var after = codec.Persist(NotificationPublicationCodec.Apply(before.Catalog, request), before);
            var statuses = request.Change is NotificationCatalogChange.Save or NotificationCatalogChange.Delete
                ? new SecretFieldStore(instance, database).ReadNotificationStates(request.TaskId!.Value, field =>
                    request.Change == NotificationCatalogChange.Save &&
                    (edits.SingleOrDefault(edit => edit.Field == field)?.Disposition ?? SecretDisposition.Keep) == SecretDisposition.Keep ? held : null)
                : new Dictionary<NotificationSecretField, SecretFieldStatus>();
            var original = ReadSecrets(request, edits, operationId,
                field => new(statuses[field].Revision, statuses[field].SecretId));
            var identity = new OperationIdentity(operationId, subject,
                NotificationPublicationCodec.Digest(instance.InstanceId, subject, request, original), NotificationPublicationCodec.Kind(request.Change));
            var changes = ImmutableArray.CreateBuilder<NotificationSecretChange>();
            using var batch = request.Change == NotificationCatalogChange.Save ?
                PreparedSecretBatch.Acquire(instance, root, resources, identity, request.TaskId!.Value, original) : null;
            foreach (var item in original)
            {
                PreparedSecretPayload? payload = null;
                SecretFieldRetirement? retirement = null;
                if (item.Disposition == SecretDisposition.Set)
                {
                    payload = new PreparationPlanCodec(instance, contracts, database).FreezeNotification(batch!, item.Field,
                        edits.Single(edit => edit.Field == item.Field).Value!);
                    payloads.Add(payload);
                    retirement = payload.Retirement;
                }
                else if (item.Disposition == SecretDisposition.Clear && item.Before.SecretId is { } oldId)
                {
                    retirement = SecretFieldRetirement.Prepare(instance, database,
                        NotificationPublicationCodec.ChildOperation(operationId, item.Field), oldId);
                    held.Add(retirement);
                }
                var plan = payload?.Plan.ReadWire();
                var next = SecretMutationPolicy.Apply(item.Before, item.Before.Revision, item.Disposition,
                    plan is null ? null : Guid.Parse(plan.Candidate.SecretId));
                var readable = item.Disposition == SecretDisposition.Set ||
                    item.Disposition == SecretDisposition.Keep && statuses[item.Field].IsReadable;
                changes.Add(new(item.Field, NotificationPublicationCodec.ChildOperation(operationId, item.Field), item.Disposition,
                    item.Before, next, readable, item.ReplayProof, plan is null ? null : Guid.Parse(plan.JournalId),
                    payload?.Reference, retirement?.DescribeNotification()));
            }
            var document = new NotificationPublicationDocument("nexus.notification.publication", 1, instance.InstanceId,
                operationId, subject, identity.RequestDigest, request, before.Reference, after.Reference, changes.ToImmutable());
            var publication = new NotificationPublicationCodec(instance, contracts).Persist(document, before, after, protectedBlobs);
            plans.Seal();
            return new(publication, payloads.ToImmutable(), held, plans);
        }
        catch
        {
            foreach (var payload in payloads) payload.Dispose();
            for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose();
            throw;
        }
    }

    private static void RequireExpectedRevision(NotificationCatalogCursor? cursor, NotificationCatalogRequest request)
    {
        if ((cursor?.Revision ?? 0) != request.ExpectedCatalogRevision) throw new InvalidOperationException("notification_revision_conflict");
    }

    internal static void RequireEdits(NotificationCatalogRequest request, IReadOnlyList<NotificationSecretEdit> edits)
    {
        if (edits is null || edits.Count > 5 || edits.Select(edit => edit.Field).Distinct().Count() != edits.Count ||
            request.Change != NotificationCatalogChange.Save && edits.Count != 0)
            throw new ArgumentException("notification_secret_edits_invalid");
        foreach (var edit in edits)
            if (!Enum.IsDefined(edit.Field) || !Enum.IsDefined(edit.Disposition) || edit.ExpectedRevision is < 0 or > SecretFieldReference.MaximumRevision ||
                (edit.Disposition == SecretDisposition.Set) != (edit.Value is not null))
                throw new ArgumentException("notification_secret_edit_invalid");
    }

    internal ImmutableArray<NotificationSecretRequest> ReadSecrets(NotificationCatalogRequest request, IReadOnlyList<NotificationSecretEdit> edits,
        Guid operationId, Func<NotificationSecretField, SecretFieldReference> readBefore)
    {
        if (request.Change is not (NotificationCatalogChange.Save or NotificationCatalogChange.Delete)) return [];
        return Enum.GetValues<NotificationSecretField>().Select(field =>
        {
            var edit = edits.SingleOrDefault(item => item.Field == field);
            var before = readBefore(field);
            if (edit is not null && edit.ExpectedRevision != before.Revision) throw new InvalidOperationException("secret_revision_conflict");
            var disposition = request.Change == NotificationCatalogChange.Delete ? SecretDisposition.Clear : edit?.Disposition ?? SecretDisposition.Keep;
            string? proof = null;
            if (disposition == SecretDisposition.Set)
            {
                var key = SecretFieldKey.NotificationTask(instance.InstanceId, request.TaskId!.Value, field);
                var child = SecretFieldStore.Identity(NotificationPublicationCodec.ChildOperation(operationId, field), key, before.Revision, disposition);
                using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, domains: DatabaseDomain.Runtime | DatabaseDomain.System);
                proof = SecretReplayProof.Compute(instance, connection, child, edit!.Value!);
            }
            return new NotificationSecretRequest(field, disposition, before, proof);
        }).ToImmutableArray();
    }
}
