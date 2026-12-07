using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Security.Cryptography;
using System.Text.Json;

namespace NexusPipeline.Platform.Maintenance;

public sealed record FrozenCleanupItem(string StepId, BlobReference Blob, PhysicalObjectIdentity ParentIdentity, PhysicalObjectIdentity Identity);
public sealed record FrozenFileCleanup(Guid InstanceId, Guid OperationId, Guid JournalId, IReadOnlyList<FrozenCleanupItem> Items);

public sealed class CleanupPlanCodec(RuntimeInstance instance, ContractReader contracts, RuntimePayloadStore blobs,
    NexusStateDatabase? database, PayloadApplyRoots? payloadRoots)
{
    internal const int MaximumItems = 256;

    public FrozenFileCleanup Capture(Guid operationId, Guid journalId, IReadOnlyList<BlobReference> candidates)
    {
        if (candidates.Count is < 1 or > MaximumItems || candidates.Distinct().Count() != candidates.Count)
            throw new ArgumentException("cleanup_candidates_invalid");
        var items = new List<FrozenCleanupItem>();
        foreach (var blob in candidates.OrderBy(item => item.Sha256, StringComparer.Ordinal))
        {
            CleanupCandidateFiles.Validate(blob);
            var path = CleanupCandidateFiles.PathFor(instance, blob);
            using var input = CleanupCandidateFiles.OpenVerified(instance, blob);
            items.Add(new($"remove-{items.Count:000}", blob, PhysicalObjectIdentity.Read(Path.GetDirectoryName(path)!),
                PhysicalObjectIdentity.Read(input.SafeFileHandle)));
        }
        var plan = new FrozenFileCleanup(instance.InstanceId, operationId, journalId, items.AsReadOnly());
        Validate(plan);
        return plan;
    }

    public BlobReference Persist(FrozenFileCleanup plan)
    {
        _ = (contracts, database, payloadRoots);
        Validate(plan);
        var wire = new FileCleanupPlan
        {
            Format = "nexus.file.cleanup-plan", Version = 1, InstanceId = plan.InstanceId.ToString("D"),
            OperationId = plan.OperationId.ToString("D"), JournalId = plan.JournalId.ToString("D"), OperationKind = "fileCleanup",
            Items = plan.Items.Select(item => new FileCleanupPlanItemsItem
            {
                StepId = item.StepId, RelativePath = item.Blob.RelativePath, SizeBytes = item.Blob.SizeBytes, Sha256 = item.Blob.Sha256,
                ParentIdentity = new() { VolumeSerial = item.ParentIdentity.VolumeSerial, FileId = item.ParentIdentity.FileId },
                Identity = new() { VolumeSerial = item.Identity.VolumeSerial, FileId = item.Identity.FileId }
            }).ToArray()
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(wire);
        return blobs.PersistPlan(bytes);
    }

    public FrozenFileCleanup Read(BlobReference reference)
    {
        if (reference.RelativePath != $"blobs/plans/{reference.Sha256}.json" || reference.SizeBytes > StrictJson.MaximumBytes)
            throw new IOException("cleanup_plan_reference_invalid");
        using var input = blobs.OpenVerified(reference);
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        var wire = StrictJson.ReadFrozen<FileCleanupPlan>(bytes);
        if (wire.Format != "nexus.file.cleanup-plan" || wire.Version != 1 || wire.OperationKind != "fileCleanup" || wire.ExtensionWork is not null)
            throw new IOException("cleanup_plan_identity_invalid");
        var plan = new FrozenFileCleanup(Guid.Parse(wire.InstanceId), Guid.Parse(wire.OperationId), Guid.Parse(wire.JournalId),
            Array.AsReadOnly(wire.Items.Select(item => new FrozenCleanupItem(item.StepId, new(item.RelativePath, item.SizeBytes, item.Sha256),
                new(item.ParentIdentity.VolumeSerial, item.ParentIdentity.FileId), new(item.Identity.VolumeSerial, item.Identity.FileId))).ToArray()));
        Validate(plan);
        return plan;
    }

    private void Validate(FrozenFileCleanup plan)
    {
        if (plan.InstanceId != instance.InstanceId || blobs.Instance.InstanceId != instance.InstanceId ||
            plan.OperationId == Guid.Empty || plan.JournalId == Guid.Empty || plan.Items.Count > MaximumItems ||
            plan.Items.Select(item => item.Blob.Sha256).Distinct(StringComparer.Ordinal).Count() != plan.Items.Count)
            throw new IOException("cleanup_plan_identity_invalid");
        if (plan.Items.Count == 0) throw new IOException("cleanup_plan_identity_invalid");
        for (var index = 0; index < plan.Items.Count; index++)
        {
            var item = plan.Items[index];
            CleanupCandidateFiles.Validate(item.Blob);
            if (item.StepId != $"remove-{index:000}" ||
                item.Blob.SizeBytes is < 0 or > 1_073_741_824 || !IsHex(item.Blob.Sha256, 64) ||
                !IsHex(item.ParentIdentity.VolumeSerial, 16) || !IsHex(item.ParentIdentity.FileId, 32) ||
                !IsHex(item.Identity.VolumeSerial, 16) || !IsHex(item.Identity.FileId, 32) ||
                item.ParentIdentity.VolumeSerial != item.Identity.VolumeSerial)
                throw new IOException("cleanup_plan_item_invalid");
        }
    }

    private static bool IsHex(string value, int length) => value.Length == length && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');
}

internal static class CleanupCandidateFiles
{
    internal static Guid? SecretId(BlobReference item)
    {
        const string prefix = "secrets/";
        if (!item.RelativePath.StartsWith(prefix, StringComparison.Ordinal)) return null;
        const string suffix = ".dpapi";
        var name = item.RelativePath[prefix.Length..];
        if (name.Length != 36 + suffix.Length || !name.EndsWith(suffix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(name[..36], "D", out var id) || id == Guid.Empty || name[..36] != id.ToString("D"))
            throw new IOException("cleanup_secret_path_invalid");
        return id;
    }

    internal static void Validate(BlobReference item)
    {
        var secret = SecretId(item);
        if (item.Sha256.Length != 64 || item.Sha256.Any(character => character is not (>= 'a' and <= 'f' or >= '0' and <= '9')) ||
            (secret is null && item.RelativePath != $"blobs/content/{item.Sha256}.bin") ||
            item.SizeBytes < (secret is null ? 0 : 1) || item.SizeBytes > (secret is null ? 1_073_741_824 : 1_048_576))
            throw new IOException("cleanup_content_path_invalid");
    }

    internal static string ResourceKey(BlobReference item)
    {
        Validate(item);
        return SecretId(item) is { } id ? "secret-payload:" + id.ToString("D") : "blob:" + item.Sha256;
    }

    internal static string PathFor(RuntimeInstance instance, BlobReference item)
    {
        Validate(item);
        return SecretId(item) is null ? Automation.AutomationAttachmentFiles.PathFor(instance, item.Sha256) :
            PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(instance.RuntimeRoot, item.RelativePath));
    }

    internal static FileStream OpenVerified(RuntimeInstance instance, BlobReference item)
    {
        var path = PathFor(instance, item);
        var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (input.Length != item.SizeBytes || Convert.ToHexStringLower(SHA256.HashData(input)) != item.Sha256)
                throw new IOException("cleanup_secret_bytes_unverified");
            input.Position = 0;
            return input;
        }
        catch { input.Dispose(); throw; }
    }
}

internal static class FileCleanupItems
{
    internal static IReadOnlyList<string> Steps(FrozenFileCleanup plan) =>
        Array.AsReadOnly(plan.Items.Select(item => item.StepId).ToArray());

    internal static IReadOnlyList<string> Keys(FrozenFileCleanup plan) =>
        Array.AsReadOnly(plan.Items.Select(item => CleanupCandidateFiles.ResourceKey(item.Blob)).Order(StringComparer.Ordinal).ToArray());

    internal static IReadOnlyList<ResourceClaim> Claims(FrozenFileCleanup plan) =>
        Array.AsReadOnly(Keys(plan).Select(key => new ResourceClaim(key, ResourceClaimMode.Mutation)).ToArray());
}
