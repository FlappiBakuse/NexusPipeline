using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Storage;
using System.Collections.Immutable;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;

namespace NexusPipeline.Platform.Extensions;

internal static class ExtensionWorkRequest
{
    internal static Guid PageOperation(Guid instance, Guid producer, Guid? previous) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"nexus.extension.work-page/1/{instance:D}/{producer:D}/{previous:D}")).AsSpan(0, 16));

    internal static OperationIdentity Identity(RuntimeInstance instance, Guid id, string subject, Guid producer,
        BlobReference plan, Guid? previous, BlobReference? previousPlan)
    {
        ExtensionWorkCodec.Reference(plan);
        if (producer == Guid.Empty || (previous is null) != (previousPlan is null)) throw new IOException("extension_work_request_unbound");
        if (previousPlan is not null) ExtensionWorkCodec.Reference(previousPlan);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Format = "nexus.extension.work-request", Version = 1, instance.InstanceId,
            Producer = producer, Plan = plan, Previous = previous, PreviousPlan = previousPlan
        });
        return new(id, subject, Convert.ToHexStringLower(SHA256.HashData(bytes)), "file.cleanup");
    }
}

internal static class ExtensionWorkClaims
{
    internal static ImmutableArray<ResourceClaim> Read(BoundExtensionWork origin)
    {
        var source = origin.Producer.Source;
        var proof = origin.Proof;
        var claims = PhysicalResourceAdmission.Merge(source.Claims.Where(item =>
                item.Mode == ResourceClaimMode.Reference && item.ResourceKey.StartsWith("filesystem:", StringComparison.Ordinal))
            .Concat(new ResourceClaim[]
            {
                new("extension:" + source.ExtensionId, ResourceClaimMode.Mutation),
                new("runtime:payloads", ResourceClaimMode.Reference),
                new(PhysicalResourceAdmission.EntryKey(proof.ParentIdentity, Path.GetFileName(proof.WorkspacePath)), ResourceClaimMode.Mutation),
                new(ObjectKey(proof.WorkspaceIdentity), ResourceClaimMode.Mutation)
            }).Concat(proof.Nodes.Where(node => node.Kind == FileObjectKind.File)
                .Select(node => new ResourceClaim(ObjectKey(node.Identity), ResourceClaimMode.Mutation))));
        if (claims.Length > 4096) throw new IOException("extension_work_claim_limit");
        return claims;
    }

    internal static string ObjectKey(PhysicalObjectIdentity identity) =>
        "filesystem:object:" + identity.VolumeSerial + ":" + identity.FileId;
}
