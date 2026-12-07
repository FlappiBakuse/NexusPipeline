using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Automation;
using System.Runtime.ExceptionServices;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Settings;

namespace NexusPipeline.Platform.Maintenance;

public sealed class JournalStartupAdmission(RuntimeInstance instance, ContractReader contracts, PayloadApplyRoots? payloadRoots,
    Maintenance.UpdateReleaseTrust? maintenanceTrust, InstanceLease? startupLease) : IDatabaseStartupAdmission
{
    public void Verify(DatabaseInspection inspection)
    {
        startupLease?.VerifyHeld(instance);
        var database = NexusStateDatabase.Inspected(inspection, instance);
        using var reads = new HistoryReadScope(instance, database, contracts, false);
        var snapshot = VerifyContents(inspection, database);
        new JournalRecoveryOwnership(database).VerifyRecoverable(snapshot.Journals);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        foreach (var work in Scheduling.PluginWorkRuns.PendingManual(instance, database, contracts))
            if (Processes.WriterStopEvidence.ObserveProcess(work.Source.Document.Creator.Process) != Core.Execution.WriterState.Stopped)
                throw new IOException("manual_work_owner_unconfirmed");
    }

    internal RecoveryRegistrySnapshot VerifyContents(DatabaseInspection inspection)
        => VerifyContents(inspection, NexusStateDatabase.Inspected(inspection, instance));

    private RecoveryRegistrySnapshot VerifyContents(DatabaseInspection inspection, NexusStateDatabase database)
    {
        using var timing = StartupProfile.Measure("database.contents");
        if (inspection.InstanceId != instance.InstanceId) throw new IOException("startup_database_instance_unbound");
        var roots = payloadRoots ?? new PayloadApplyRoots(PhysicalPathPolicy.RuntimeApplicationDirectory(), Path.Combine(instance.RuntimeRoot, "extensions"));
        using var reads = new HistoryReadScope(instance, database, contracts, false);
        var journals = new StartupJournalRecovery(instance, contracts, database, roots, maintenanceTrust);
        ExceptionDispatchInfo? inventoryFailure = null, historyFailure = null;
        // Both branches are read-only. Join them before active recovery or releasing the inspected copy.
        Parallel.Invoke(new ParallelOptions { MaxDegreeOfParallelism = 2 },
            () =>
            {
                try { VerifyInventories(database, roots); }
                catch (Exception error) { inventoryFailure = ExceptionDispatchInfo.Capture(error); }
            },
            () =>
            {
                try
                {
                    using var history = new HistoryReadScope(instance, database, contracts, false);
                    journals.InspectCompletedHistory(verifyExecution: true);
                }
                catch (Exception error) { historyFailure = ExceptionDispatchInfo.Capture(error); }
            });
        inventoryFailure?.Throw();
        historyFailure?.Throw();
        var snapshot = OperationRecoveryStore.ReadInspectedSnapshot(inspection);
        new OperationStateRecoveryEvidence(instance, new(instance, contracts), database).VerifyRecognizedAll(snapshot.Journals);
        journals.InspectBindings(snapshot, verifyExecution: true, completeActiveInventory: true);
        return snapshot;
    }

    private void VerifyInventories(NexusStateDatabase database, PayloadApplyRoots roots)
    {
        using var reads = new HistoryReadScope(instance, database, contracts, false);
        using var parents = AttemptPlanReadScope.HoldParents(instance, contracts, null);
        using (StartupProfile.Measure("inventory.AutomationDefinitionStore"))
            _ = new AutomationDefinitionStore(database).Read();
        using (StartupProfile.Measure("inventory.HostSettingsStore"))
            _ = new HostSettingsStore(database).Read();
        using (StartupProfile.Measure("inventory.ConfigurationRevisionStore"))
            Configuration.ConfigurationRevisionStore.VerifyReadOnly(instance, database, contracts);
        using (StartupProfile.Measure("inventory.ConfigurationBatchInventory"))
            Configuration.ConfigurationBatchInventory.VerifyReadOnly(instance, database, contracts);
        using (StartupProfile.Measure("inventory.ConfigurationEditInventory"))
            Configuration.ConfigurationEditInventory.VerifyReadOnly(database);
        using (StartupProfile.Measure("inventory.ConfigurationRunInventory"))
            Configuration.ConfigurationRunInventory.VerifyReadOnly(instance, database, contracts);
        using (StartupProfile.Measure("inventory.StartSourceRows"))
            Execution.StartSourceRows.VerifyInventory(instance, database, contracts);
        using (StartupProfile.Measure("inventory.RunBudgetInventory"))
            Execution.RunBudgetInventory.Verify(instance, database, contracts);
        using (StartupProfile.Measure("inventory.ExecutionRetryInventory"))
            Execution.ExecutionRetryInventory.Verify(instance, database, contracts);
        using (StartupProfile.Measure("inventory.CompletionActionStartup"))
            Execution.CompletionActionStartup.VerifyReadOnly(instance, database, contracts);
        using (StartupProfile.Measure("inventory.JournalResourceClaims"))
            JournalClaimInventory.VerifyInventory(instance, database, contracts, payloadRoots);
        using (StartupProfile.Measure("inventory.JobClosureStore"))
            JobClosureStore.VerifyConfigurations(instance, database, contracts);
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        using (StartupProfile.Measure("inventory.ExecutionCancellationStore"))
            Execution.ExecutionCancellationStore.VerifyTargets(database);
        using (StartupProfile.Measure("inventory.LogCatalogInventory"))
            Execution.LogCatalogInventory.VerifyCatalog(database);
        using (StartupProfile.Measure("inventory.ImageCatalogInventory"))
            Execution.ImageCatalogInventory.VerifyCatalog(database);
        using (StartupProfile.Measure("inventory.StartupRegistrationCoordinator"))
            Settings.StartupRegistrationCoordinator.VerifyReadOnly(database);
        using (StartupProfile.Measure("inventory.Secrets"))
            new NexusPipeline.Platform.Security.SecretDocumentInventory(instance, database, contracts).Verify();
        using (StartupProfile.Measure("inventory.SecretFieldStore"))
            SecretFieldStore.VerifyInventory(database);
        using (StartupProfile.Measure("inventory.MaintenancePendingInventory"))
            Maintenance.MaintenancePendingInventory.VerifyReadOnly(instance, database, contracts, roots);
    }
}
