using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage.Notifications;

[SupportedOSPlatform("windows")]
internal static class NotificationPlanReclamation
{
    internal static void Reclaim(RuntimeInstance instance, StateDatabase database, InstanceLease lease, ContractReader contracts)
    {
        lease.VerifyHeld(instance);
        DatabaseLayout.RequireInstance(database, instance);
        var directory = new NotificationPlanSegmentStore(instance, contracts).DirectoryPath;
        using var namespaceLease = StableDirectoryLease.Acquire(directory);
        var parent = PhysicalObjectIdentity.Read(directory);
        using var connection = DatabaseConnections.Open(database.DatabasePath, domains: DatabaseDomain.Runtime | DatabaseDomain.Notifications);
        // The startup lease excludes a second Host. The SQLite writer reservation also protects the active map.
        using var transaction = connection.BeginTransaction(deferred: false);
        var active = NotificationPlanRows.ReadActive(connection, transaction).Values.Select(item => item.Segment.Sha256)
            .ToHashSet(StringComparer.Ordinal);
        var candidates = new List<FileObjectDeletion>();
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) != 0) continue;
            var name = file.Name;
            var digest = name.EndsWith(".bin", StringComparison.Ordinal) ? name[..^4] : null;
            if (digest is not null ? !FileEffectRows.IsDigest(digest) || active.Contains(digest) : !IsStaging(name)) continue;
            var intent = Inspect(instance.InstanceId, parent, file.FullName, digest);
            if (intent is not null) candidates.Add(intent);
        }
        if (candidates.Count == 0) return;
        try { new NotificationPublicationInventory(instance, database, contracts).VerifyReadOnly(); }
        catch (Exception error) when (error is IOException or SqliteException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("notification_plan_reclamation_deferred: {0}", error.Message);
            return;
        }
        foreach (var intent in candidates)
        {
            try { _ = PhysicalObjectDeletion.TryDeleteUnreferenced(intent, static () => true); }
            catch (IOException error) when (error.InnerException is Win32Exception { NativeErrorCode: 2 or 5 or 32 or 33 } ||
                error.Message is "deletion_object_identity_changed" or "deletion_object_bytes_changed" or "configuration_multiple_links_rejected")
            {
                // An open reader or a changed file leaves the candidate for the next start.
            }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static bool IsStaging(string name) =>
        name.Length == 41 && name[0] == '.' && name.EndsWith(".staging", StringComparison.Ordinal) &&
        Guid.TryParseExact(name.AsSpan(1, 32), "N", out _);

    private static FileObjectDeletion? Inspect(Guid instanceId, PhysicalObjectIdentity parent, string path, string? digest)
    {
        try
        {
            using var input = PhysicalObjectIdentity.OpenContentRead(path);
            if (input.Length > NotificationPlanSegment.MaximumSize) return null;
            PhysicalObjectIdentity.RequireSingleLink(input.SafeFileHandle);
            var bytes = new byte[(int)input.Length];
            input.ReadExactly(bytes);
            var reference = NotificationPlanSegment.VerifyUnindexed(instanceId, bytes, digest);
            return new(path, parent, PhysicalObjectIdentity.Read(input.SafeFileHandle), FileObjectKind.File,
                reference.SizeBytes, reference.Sha256);
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }
}
