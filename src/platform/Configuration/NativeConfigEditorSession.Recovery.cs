using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

public sealed partial class NativeConfigEditorSession
{
    internal static void RecoverSessions(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        InstanceLease lease, RecoveryIndex index, PayloadApplyRoots? payloadRoots)
    {
        lease.VerifyHeld(instance);
        try
        {
            if (!database.Recovery.RequiresConfirmation)
            {
                new ActiveRunBackups(instance, lease).ReconcileCompleted();
                database.Write((connection, transaction) => DatabaseConnections.Execute(connection, transaction, """
                    UPDATE main.operations AS o SET status='completed'
                    WHERE status='accepted' AND operation_kind IN ('configuration.edit.begin','configuration.edit.begin-draft')
                        AND NOT EXISTS (SELECT 1 FROM main.operation_journals j WHERE j.operation_id=o.operation_id AND j.phase<>'committed')
                        AND NOT EXISTS (SELECT 1 FROM main.active_backups b WHERE b.run_id=o.operation_id);
                    """), durable: false);
            }
            ConfigurationRecoveryHolds.Publish(database, index, payloadRoots);
        }
        catch { index.BlockUnknown("configuration_edit_reconciliation_required"); throw; }
    }
}
