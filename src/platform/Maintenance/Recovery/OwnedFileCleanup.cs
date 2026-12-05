using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Maintenance;

internal sealed class OwnedFileCleanup(RuntimeInstance instance, NexusStateDatabase database)
{
    internal CleanupItemState Inspect(FrozenCleanupItem item, bool readReferences)
    {
        try
        {
            var path = CleanupCandidateFiles.PathFor(instance, item.Blob);
            if (PhysicalObjectIdentity.Read(Path.GetDirectoryName(path)!) != item.ParentIdentity) return CleanupItemState.Unknown;
            using var input = CleanupCandidateFiles.OpenVerified(instance, item.Blob);
            if (PhysicalObjectIdentity.Read(input.SafeFileHandle) != item.Identity) return CleanupItemState.Unknown;
            return !readReferences || IsReferenced(item.Blob) ? CleanupItemState.Referenced : CleanupItemState.VerifiedUnreferenced;
        }
        catch (IOException) { return CleanupItemState.Unknown; }
    }

    internal IReadOnlyDictionary<string, CleanupItemState> Inspect(IReadOnlyList<FrozenCleanupItem> items, bool readReferences) =>
        items.ToDictionary(item => item.StepId, item => Inspect(item, readReferences), StringComparer.Ordinal);

    internal CleanupStepResult RemoveVerified(FrozenCleanupItem item)
    {
        var path = CleanupCandidateFiles.PathFor(instance, item.Blob);
        var intent = new FileObjectDeletion(path, item.ParentIdentity, item.Identity, FileObjectKind.File,
            item.Blob.SizeBytes, item.Blob.Sha256);
        return PhysicalObjectDeletion.TryDeleteUnreferenced(intent, () => !IsReferenced(item.Blob))
            ? CleanupStepResult.Deleted : CleanupStepResult.SkippedReferenced;
    }

    private bool IsReferenced(BlobReference reference)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        if (CleanupCandidateFiles.SecretId(reference) is { } secret)
        {
            using var check = DatabaseConnections.Command(connection, null,
                """
                SELECT state<>'retired' OR EXISTS(SELECT 1 FROM secret_fields WHERE secret_id=$0)
                FROM secret_payloads WHERE secret_id=$0 AND digest=$1 AND size_bytes=$2;
                """, secret.ToString("D"), reference.Sha256, reference.SizeBytes);
            return check.ExecuteScalar() is long current ? current != 0 : throw new IOException("cleanup_secret_reference_unverified");
        }
        using var command = DatabaseConnections.Command(connection, null,
            "SELECT 1 FROM automation_assets WHERE digest=$0 LIMIT 1;", reference.Sha256);
        return command.ExecuteScalar() is not null;
    }
}
