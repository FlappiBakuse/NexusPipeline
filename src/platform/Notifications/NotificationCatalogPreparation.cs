using System.Collections.Immutable;
using System.Runtime.Versioning;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Notifications;

public sealed record NotificationSecretEdit(NotificationSecretField Field, long ExpectedRevision,
    SecretDisposition Disposition, SecretValue? Value);

internal sealed class PreparedNotificationPublication(NotificationPublicationSnapshot publication,
    IReadOnlyDictionary<Guid, SecretPayloadLease> payloads, List<IDisposable> held) : IDisposable
{
    internal NotificationPublicationSnapshot Publication { get; } = publication;
    internal IReadOnlyDictionary<Guid, SecretPayloadLease> Payloads { get; } = payloads;
    internal IEnumerable<NotificationCredentialRetirement> Retirements => held.OfType<NotificationCredentialRetirement>();

    internal void RequireReadablePayloads()
    {
        foreach (var payload in held.OfType<SecretPayloadLease>()) payload.RequireCurrent();
    }

    public void Dispose()
    {
        foreach (var payload in Payloads.Values) payload.Dispose();
        for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose();
        held.Clear();
    }
}

[SupportedOSPlatform("windows")]
internal sealed class NotificationCatalogPreparation(RuntimeInstance instance, NexusStateDatabase database)
{
    internal PreparedNotificationPublication Freeze(Guid operationId, string subject, NotificationCatalogRequest request,
        IReadOnlyList<NotificationSecretEdit> edits, ISecretPreparationObserver? observer)
    {
        RequireEdits(request, edits);
        var held = new List<IDisposable>();
        var payloads = new Dictionary<Guid, SecretPayloadLease>();
        try
        {
            var live = NotificationConfigDocument.Read(instance);
            if (live.Revision != request.ExpectedCatalogRevision) throw new NotificationTaskException("notification_revision_conflict");
            var codec = new NotificationCatalogCodec(instance);
            var before = codec.Persist(live.Catalog());
            var after = codec.Persist(NotificationPublicationCodec.Apply(before.Catalog, request));
            var statuses = request.Change is NotificationCatalogChange.Save or NotificationCatalogChange.Delete
                ? new SecretFieldStore(instance, database, null).ReadNotificationStates(request.TaskId!.Value, field =>
                    request.Change == NotificationCatalogChange.Save &&
                    (edits.SingleOrDefault(edit => edit.Field == field)?.Disposition ?? SecretDisposition.Keep) == SecretDisposition.Keep ? held : null, null)
                : new Dictionary<NotificationSecretField, SecretFieldStatus>();
            foreach (var (field, status) in statuses) live.RequireSecret(request.TaskId!.Value, field, status.SecretId);
            var original = ReadSecrets(request, edits, operationId,
                field => new(statuses[field].Revision, statuses[field].SecretId));
            var identity = new OperationIdentity(operationId, subject,
                NotificationPublicationCodec.Digest(instance.InstanceId, subject, request, original), NotificationPublicationCodec.Kind(request.Change));
            var changes = ImmutableArray.CreateBuilder<NotificationSecretChange>();
            var files = new SecretPayloadFiles(instance, new UserSecretProtector());
            foreach (var item in original)
            {
                SecretPayloadLease? payload = null;
                NotificationCredentialRetirement? retirement = null;
                var child = NotificationPublicationCodec.ChildOperation(operationId, item.Field);
                if (item.Disposition == SecretDisposition.Set)
                {
                    payload = files.WriteCandidate(SecretFieldKey.NotificationTask(instance.InstanceId, request.TaskId!.Value, item.Field),
                        edits.Single(edit => edit.Field == item.Field).Value!);
                    payloads.Add(child, payload);
                    observer?.Reached(SecretPreparationPoint.CiphertextFlushed, child);
                }
                if (item.Disposition != SecretDisposition.Keep && item.Before.SecretId is { } oldId)
                {
                    retirement = NotificationCredentialRetirement.Prepare(instance, database, child, oldId);
                    held.Add(retirement);
                }
                var next = SecretMutationPolicy.Apply(item.Before, item.Before.Revision, item.Disposition,
                    payload?.Identity.SecretId);
                var readable = item.Disposition == SecretDisposition.Set ||
                    item.Disposition == SecretDisposition.Keep && statuses[item.Field].IsReadable;
                changes.Add(new(item.Field, child, item.Disposition,
                    item.Before, next, readable, item.ReplayProof, retirement?.DescribeNotification()));
            }
            var document = new NotificationPublicationDocument("nexus.notification.publication", 1, instance.InstanceId,
                operationId, subject, identity.RequestDigest, request, before.Reference, after.Reference, changes.ToImmutable());
            var publication = new NotificationPublicationCodec(instance).Persist(document, before, after);
            return new(publication, payloads, held);
        }
        catch
        {
            foreach (var payload in payloads.Values) payload.Dispose();
            for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose();
            throw;
        }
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
                using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
                proof = CredentialIdentity.Compute(instance, connection, child, edit!.Value!);
            }
            return new NotificationSecretRequest(field, disposition, before, proof);
        }).ToImmutableArray();
    }
}
