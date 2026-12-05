using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Extensions;

namespace NexusPipeline.Platform.Maintenance;

public sealed class OwnedCleanupExecutor(RuntimeInstance instance, ContractReader contracts, NexusStateDatabase database, RecoveryIndex index)
{
    public FileCleanupResult Execute(Guid journalId, InstanceLease instanceLease, ResourceOperationLease resources,
        PayloadApplyRoots? roots)
        => ExecuteCore(journalId, instanceLease, resources, roots, null, null);

    internal FileCleanupResult ExecutePrepared(Guid journalId, InstanceLease instanceLease, ResourceOperationLease resources,
        PayloadApplyRoots roots, ExtensionWorkExecution work, ICleanupPersistenceObserver? observer) =>
        ExecuteCore(journalId, instanceLease, resources, roots, work, observer);

    private FileCleanupResult ExecuteCore(Guid journalId, InstanceLease instanceLease, ResourceOperationLease resources,
        PayloadApplyRoots? roots, ExtensionWorkExecution? work, ICleanupPersistenceObserver? observer)
    {
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot)
            throw new IOException("cleanup_executor_instance_unbound");
        var registry = new OperationRecoveryStore(database);
        var registered = registry.ReadJournal(journalId);
        var plan = CleanupJournalBinding.ReadPlan(instance, contracts, registered, database, roots);
        if (plan.ExtensionWork is not null && work is null) throw new IOException("extension_work_executor_authority_required");
        var writers = new JournalWriterStore(database);
        CleanupWriterObservation Observe()
        {
            instanceLease.VerifyHeld(instance);
            if (!resources.IsActive || resources.OperationId != registered.OperationId ||
                !FileCleanupItems.Claims(plan).All(expected => resources.Claims.Contains(expected)))
                throw new IOException("cleanup_executor_resource_lease_required");
            // Only this proven, worker-free executor is excluded; every other writer must have stopped.
            work?.Require(plan);
            var current = writers.RequireCurrentExecutor(journalId, work?.Executor);
            var observation = writers.Observe(journalId, current);
            return new(instance.InstanceId, journalId, observation.IsComplete, observation.State);
        }
        var initialObservation = Observe();
        var scopedAdmission = roots is not null && work is not null &&
            initialObservation is { IsComplete: true, State: WriterState.Stopped };
        if (!scopedAdmission) instanceLease.PublishExecution(() => index.BlockUnknown("cleanup_execution_active"));
        try
        {
            if (scopedAdmission)
                PublishReconciled(() =>
                {
                    if (index.Current.IsReady && Observe() is { IsComplete: true, State: WriterState.Stopped })
                        VerifyAdmission();
                });
            var session = new CleanupRecoverySession(instance, journalId, contracts, database, Observe, observer, roots, work, instanceLease);
            using var evidence = registered.Phase == JournalPhase.Prepared ? work?.ProtectEvidence(plan) : null;
            var recovery = new FileCleanupRecovery(session);
            return registered.Phase == JournalPhase.Prepared ? recovery.Execute() : recovery.Recover(false);
        }
        finally
        {
            try { PublishReconciled(VerifyAdmission); }
            catch (Exception error) when (error is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                var reason = error.Message.Length is > 0 and <= 160 && error.Message.All(value =>
                    value is >= 'a' and <= 'z' or >= '0' and <= '9' or '_') ? error.Message : error.GetType().Name;
                Console.Error.WriteLine($"cleanup_execution_reconciliation_required {reason}");
            }
        }

        void PublishReconciled(Action action) => instanceLease.PublishExecution(() =>
        {
            try { action(); }
            catch
            {
                index.BlockUnknown("cleanup_execution_reconciliation_required");
                throw;
            }
        });

        void VerifyAdmission()
        {
            IRecoveryEvidence evidence = roots is null ? new OperationStateRecoveryEvidence(instance, new(instance, contracts), database) :
                OperatingSystem.IsWindows() ? new NexusPipeline.Platform.Execution.AdmissionPublicationEvidence(
                    instance, database, contracts, roots, journalId) :
                throw new PlatformNotSupportedException();
            new RecoveryCoordinator(registry, evidence, index, null).VerifyAndPublish();
            if (roots is not null)
                NexusPipeline.Platform.Configuration.ConfigurationRecoveryHolds.Publish(database, index, roots);
        }
    }
}

