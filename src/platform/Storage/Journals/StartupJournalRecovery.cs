using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage.Automation;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace NexusPipeline.Platform.Storage.Journals;

public sealed class StartupJournalRecovery(RuntimeInstance instance, ContractReader contracts, NexusStateDatabase database, PayloadApplyRoots roots,
    Maintenance.UpdateReleaseTrust? maintenanceTrust = null)
{
    private readonly JournalRecoveryOwnership _ownership = new(database);

    public RecoveryIndex Recover(InstanceLease lease)
    {
        using var profile = StartupProfile.Begin("operations.recovery");
        lease.VerifyHeld(instance);
        using var reads = new HistoryReadScope(instance, database, contracts, observeExternalCommits: true);
        var registry = new OperationRecoveryStore(database);
        var before = registry.ReadActiveSnapshot();
        Console.Error.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { kind = "startup.active-journals", count = before.Journals.Count }));
        var evidence = new OperationStateRecoveryEvidence(instance, new(instance, contracts), database);
        IRecoveryEvidence completionEvidence = OperatingSystem.IsWindows()
            ? new SnapshotCompletionEvidence(instance, database, contracts) : evidence;
        var index = new RecoveryIndex();
        using (StartupProfile.Measure("recovery.publish"))
            new RecoveryCoordinator(registry, completionEvidence, index, _ownership).RecoverAndPublish(
                completionEvidence as IRecoveryPreflight ?? evidence, Handlers(lease));
        using (StartupProfile.Measure("recovery.configuration"))
            Configuration.ConfigurationEditRecovery.ReconcileAndPublish(instance, database, contracts, lease, index, roots);
        return index;
    }

    internal void VerifyReadOnly(RecoveryRegistrySnapshot snapshot)
    {
        InspectBindings(snapshot);
        _ownership.VerifyStopped(snapshot.Journals);
    }

    internal void InspectBindings(RecoveryRegistrySnapshot snapshot, bool completeActiveInventory = true, bool verifyExecution = false)
    {
        using var timing = StartupProfile.Measure("history.bindings");
        using var parents = AttemptPlanReadScope.HoldParents(instance, contracts);
        if (snapshot.Journals.Count == 1 && new OperationStateStore(instance, contracts).Exists(snapshot.Journals[0].JournalId))
            AttemptPlanReadScope.SelectParent(instance, contracts, snapshot.Journals[0].JournalId);
        RecoveryRegistryPolicy.Verify(snapshot);
        if (!completeActiveInventory)
        {
            new OperationStateRecoveryEvidence(instance, new(instance, contracts), database).VerifyRecognizedScope(snapshot.Journals);
            if (OperatingSystem.IsWindows()) new Configuration.SnapshotCompletionPreflight(instance, database, contracts).Verify(snapshot.Journals);
        }
        else if (OperatingSystem.IsWindows()) new SnapshotCompletionEvidence(instance, database, contracts).VerifyRecognizedAll(snapshot.Journals);
        else new OperationStateRecoveryEvidence(instance, new(instance, contracts), database).VerifyRecognizedAll(snapshot.Journals);
        var handlers = Handlers().ToDictionary(item => item.Kind);
        var prepared = new List<IJournalRecoveryWork>();
        try
        {
            foreach (var journal in snapshot.Journals)
            {
                using var preparation = StartupProfile.Measure("history.prepare." + journal.Kind);
                if (verifyExecution && journal.Kind == JournalKind.RunAttempt && OperatingSystem.IsWindows() &&
                    new OperationStateStore(instance, contracts).Exists(journal.JournalId))
                    ExecutionHistoryInventory.Verify(instance, database, contracts, journal);
                else prepared.Add(handlers[journal.Kind].Prepare(journal));
            }
        }
        finally
        {
            for (var index = prepared.Count - 1; index >= 0; index--) prepared[index].Dispose();
        }
    }

    internal void InspectCompletedHistory(bool verifyExecution = false)
    {
        using var timing = StartupProfile.Measure("history.completed");
        var registry = new OperationRecoveryStore(database);
        long count = 0;
        ExceptionDispatchInfo? failure = null;
        Parallel.ForEach(Partitioner.Create(registry.ReadCompleted(), EnumerablePartitionerOptions.NoBuffering),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8) },
            () => new HistoryReadScope(instance, database, contracts), (snapshot, loop, scope) =>
            {
                try
                {
                    InspectBindings(snapshot, completeActiveInventory: false, verifyExecution);
                    Interlocked.Add(ref count, snapshot.Journals.Count);
                }
                catch (Exception error)
                {
                    Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(error), null);
                    loop.Stop();
                }
                return scope;
            }, scope => scope.Dispose());
        failure?.Throw();
        Console.Error.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { kind = "startup.completed-journals", count }));
    }

    private IReadOnlyList<IJournalRecoveryHandler> Handlers(InstanceLease? executionLease = null) => [
        new ConfigurationRecoveryHandler(instance, contracts, database, JournalKind.ConfigExchange, id =>
        {
            var observed = _ownership.Observe(id);
            return new(instance.InstanceId, id, observed.IsComplete, observed.State);
        }, executionLease),
        new ConfigurationRecoveryHandler(instance, contracts, database, JournalKind.ConfigEdit, id =>
        {
            var observed = _ownership.Observe(id);
            return new(instance.InstanceId, id, observed.IsComplete, observed.State);
        }, executionLease),
        new CleanupRecoveryHandler(instance, contracts, database, id =>
        {
            var observed = _ownership.Observe(id);
            return new(instance.InstanceId, id, observed.IsComplete, observed.State);
        }, payloadRoots: roots, executionLease: executionLease, recoveryOwnership: _ownership),
        new PreparedRecoveryHandler(instance, contracts, database, id =>
        {
            var observed = _ownership.Observe(id);
            return new(instance.InstanceId, id, observed.IsComplete, observed.State);
        }, executionLease: executionLease),
        Payload(JournalKind.UpdateApply, executionLease), Payload(JournalKind.ExtensionApply, executionLease),
        new AssetRecoveryHandler(instance, contracts, database, _ownership.Observe)
    ];

    private PreparedPayloadHandler Payload(JournalKind kind, InstanceLease? executionLease) => new(instance, contracts, database, roots, kind, id =>
    {
        var observed = _ownership.Observe(id);
        return new(instance.InstanceId, id, observed.IsComplete, observed.State);
    }, recoveryOwnership: _ownership, executionLease: executionLease, maintenanceTrust: maintenanceTrust);
}
