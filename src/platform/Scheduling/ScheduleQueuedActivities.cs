using System.Runtime.Versioning;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Scheduling;

[SupportedOSPlatform("windows")]
internal static class ScheduleQueuedActivities
{
    internal static void RegisterWaiting(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ResourceLeaseManager resources, ResourceOperationLease metadataRoot)
    {
        lease.VerifyHeld(instance);
        using var held = metadataRoot.Borrow(resources, metadataRoot.OperationId, [new("scheduling:state", ResourceClaimMode.Mutation)]);
        try
        {
            held.Use(() =>
            {
                using var connection = database.Open();
                using var transaction = DatabaseConnections.BeginRead(connection);
                foreach (var (id, startup) in ScheduleWaitingCapacity.ReadActivityCandidatesInside(connection, transaction))
                {
                    if (startup)
                    {
                        using var origin = PreparedExecutionOrigin.CaptureStartup(instance, database, lease, id, false, false);
                        _ = origin.RegisterUnderRoot(resources, metadataRoot);
                    }
                    else
                    {
                        PreparedExecutionOrigin.RegisterWaitingUnderRoot(instance, database, lease, resources, metadataRoot, connection, transaction, id);
                    }
                }
                transaction.Commit();
                return true;
            });
        }
        catch
        {
            resources.ReportUncertainOwnership(metadataRoot, "schedule_activity_reconciliation_required");
            throw;
        }
    }
}
