using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Notifications;

internal static class DeliveryReferenceIndex
{
    internal static HashSet<BlobReference> ReadReferenced(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        IReadOnlySet<BlobReference> candidates)
    {
        var referenced = new HashSet<BlobReference>();
        var secrets = candidates.Where(item => CleanupCandidateFiles.SecretId(item) is not null)
            .GroupBy(item => CleanupCandidateFiles.SecretId(item)!.Value).ToDictionary(group => group.Key, group => group.ToArray());
        var hasContent = secrets.Sum(item => item.Value.Length) != candidates.Count;
        void Include(IEnumerable<BlobReference> values) => referenced.UnionWith(values.Where(candidates.Contains));
        void IncludeSecret(Guid id, string digest, long sizeBytes)
        {
            if (secrets.TryGetValue(id, out var matches))
                referenced.UnionWith(matches.Where(item => item.Sha256 == digest && item.SizeBytes == sizeBytes));
        }
        NotificationReferenceMetadata.Visit(instance, database, contracts, (source, expanded) =>
        {
            var document = source.Document;
            if (!expanded)
                foreach (var item in document.Tasks.SelectMany(task => task.Secrets))
                    if (item.Payload is { } payload) IncludeSecret(payload.SecretId, payload.Digest, payload.SizeBytes);
            if (!hasContent) return;
            Include([document.TotalPlan, document.DefinitionBundle]);
        }, (delivery, state) =>
        {
            if (!NotificationDeliveryStates.ReleasesReferences(state.State))
            {
                foreach (var item in delivery.Document.Secrets)
                    if (item.Payload is { } payload) IncludeSecret(payload.SecretId, payload.Digest, payload.SizeBytes);
                if (state.Network?.ProxyPayload is { } proxy) IncludeSecret(proxy.SecretId, proxy.Digest, proxy.SizeBytes);
            }
            if (hasContent) Include(new NotificationDeliveryEvidence(instance, database, contracts).ReadReferences(delivery));
        }, source =>
        {
            if (!hasContent) return;
            Include([source.Document.Invocation, source.Document.Begin]);
        });
        return referenced;
    }

    internal static bool IsSecretReferenced(RuntimeInstance instance, NexusStateDatabase database,
        ContractReader contracts, Guid secretId, string digest, long sizeBytes)
    {
        var candidate = new BlobReference($"secrets/payloads/{secretId:D}-{digest}.dpapi", sizeBytes, digest);
        return ReadReferenced(instance, database, contracts, new HashSet<BlobReference> { candidate }).Contains(candidate);
    }

    internal static void VerifyReadOnly(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
    {
        NotificationReferenceInventory.VerifyReadOnly(instance, database, contracts);
    }
}
