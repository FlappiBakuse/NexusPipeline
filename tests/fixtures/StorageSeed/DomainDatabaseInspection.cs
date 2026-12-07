using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.StorageTests;

internal sealed class DomainDatabaseInspection(RuntimeInstance instance, ContractReader contracts) : IDatabaseStartupAdmission
{
    public void Verify(DatabaseInspection inspection)
    {
        var database = NexusStateDatabase.Inspected(inspection, instance);
        using var reads = new HistoryReadScope(instance, database, contracts, false);
        var registry = new OperationRecoveryStore(database);
        var active = registry.ReadActiveSnapshot();
        new OperationStateRecoveryEvidence(instance, new(instance, contracts), database).VerifyRecognizedAll(active.Journals);
        new OperationRecoveryOwnership(database).VerifyRecoverable(active.Journals);
        AttemptResourceClaims.VerifyScope(instance, database, contracts, active.Journals);
        _ = new AutomationDefinitionStore(database).Read();
        _ = new HostSettingsStore(database).Read();
        ConfigurationRevisionStore.VerifyReadOnly(instance, database, contracts);
        ConfigurationBatchInventory.VerifyReadOnly(instance, database, contracts);
        ConfigurationEditInventory.VerifyReadOnly(database);
        StartSourceRows.VerifyInventory(instance, database, contracts);
        RunBudgetInventory.Verify(instance, database, contracts);
        StartupRegistrationCoordinator.VerifyReadOnly(database);
        if (OperatingSystem.IsWindows()) VerifyWindows(database, registry);
    }

    [SupportedOSPlatform("windows")]
    private void VerifyWindows(NexusStateDatabase database, OperationRecoveryStore registry)
    {
        ConfigurationRunInventory.VerifyReadOnly(instance, database, contracts);
        ExecutionCancellationStore.VerifyTargets(database);
        LogCatalogInventory.VerifyCatalog(database);
        ImageCatalogInventory.VerifyCatalog(database);
        new SecretDocumentInventory(instance, database, contracts).Verify();
        SecretFieldStore.VerifyInventory(database);
        var states = new OperationStateStore(instance, contracts);
        foreach (var journal in registry.ReadHistory(false, ""))
            if (journal.Kind == JournalKind.RunAttempt && states.Exists(journal.JournalId))
                ExecutionHistoryInventory.Verify(instance, database, contracts, journal);
        foreach (var work in NexusPipeline.Platform.Scheduling.PluginWorkRuns.ManualRuns(database, pendingOnly: true))
            if (WriterStopEvidence.ObserveProcess(work.Source.Creator.Process) != WriterState.Stopped)
                throw new IOException("manual_work_owner_unconfirmed");
    }
}
