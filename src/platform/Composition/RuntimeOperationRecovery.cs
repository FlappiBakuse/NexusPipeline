using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Composition;

public static class RuntimeOperationRecovery
{
    public static RecoveryIndex Recover(RuntimeInstance instance, ContractReader contracts, NexusStateDatabase database,
        InstanceLease lease, PayloadApplyRoots roots)
    {
        lease.VerifyHeld(instance);
        using var profile = StartupProfile.Begin("operations.recovery", null);
        using var reads = new HistoryReadScope(instance, database, contracts, observeExternalCommits: true);
        using var parents = AttemptPlanReadScope.HoldParents(instance, contracts, null);
        var registry = new OperationRecoveryStore(database);
        var evidence = new OperationStateRecoveryEvidence(instance, new(instance, contracts), database);
        IRecoveryEvidence completion = OperatingSystem.IsWindows()
            ? new SnapshotCompletionEvidence(instance, database, contracts, null) : evidence;
        var ownership = new OperationRecoveryOwnership(database);
        var index = new RecoveryIndex();
        new RecoveryCoordinator(registry, completion, index, ownership).RecoverAndPublish(
            completion as IRecoveryPreflight ?? evidence,
            [
                new ConfigurationRecoveryHandler(instance, contracts, database, JournalKind.ConfigExchange, id => { var actual = ownership.Observe(id); return new(instance.InstanceId, id, actual.IsComplete, actual.State); }, lease),
                new ConfigurationRecoveryHandler(instance, contracts, database, JournalKind.ConfigEdit, id => { var actual = ownership.Observe(id); return new(instance.InstanceId, id, actual.IsComplete, actual.State); }, lease),
                new PreparedRecoveryHandler(instance, contracts, database, id =>
                {
                    var actual = ownership.Observe(id);
                    return new(instance.InstanceId, id, actual.IsComplete, actual.State);
                }, observer: null, executionLease: lease)
            ]);
        ConfigurationEditRecovery.ReconcileAndPublish(instance, database, contracts, lease, index, roots);
        return index;

    }
}
