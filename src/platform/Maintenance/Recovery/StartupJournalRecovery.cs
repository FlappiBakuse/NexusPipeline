using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Automation;
using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using NexusPipeline.Platform.Configuration;

namespace NexusPipeline.Platform.Maintenance;

public sealed class StartupJournalRecovery(RuntimeInstance instance, ContractReader contracts, NexusStateDatabase database, PayloadApplyRoots roots,
    Maintenance.UpdateReleaseTrust? maintenanceTrust)
{
    private readonly JournalRecoveryOwnership _ownership = new(database);

    public RecoveryIndex Recover(InstanceLease lease)
    {
        using var profile = StartupProfile.Begin("operations.recovery", null);
        lease.VerifyHeld(instance);
        using var reads = new HistoryReadScope(instance, database, contracts, observeExternalCommits: true);
        var registry = new OperationRecoveryStore(database);
        var before = registry.ReadActiveSnapshot();
        Console.Error.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { kind = "startup.active-journals", count = before.Journals.Count }));
        var evidence = new OperationStateRecoveryEvidence(instance, new(instance, contracts), database);
        IRecoveryEvidence completionEvidence = OperatingSystem.IsWindows()
            ? new SnapshotCompletionEvidence(instance, database, contracts, null) : evidence;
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
        InspectBindings(snapshot, true, false);
        _ownership.VerifyStopped(snapshot.Journals);
    }

    internal void InspectBindings(RecoveryRegistrySnapshot snapshot, bool completeActiveInventory, bool verifyExecution)
    {
        using var timing = StartupProfile.Measure("history.bindings");
        using var parents = AttemptPlanReadScope.HoldParents(instance, contracts, null);
        if (snapshot.Journals.Count == 1 && new OperationStateStore(instance, contracts).Exists(snapshot.Journals[0].JournalId))
            AttemptPlanReadScope.SelectParent(instance, contracts, snapshot.Journals[0].JournalId);
        RecoveryRegistryPolicy.Verify(snapshot);
        if (!completeActiveInventory)
        {
            new OperationStateRecoveryEvidence(instance, new(instance, contracts), database).VerifyRecognizedScope(snapshot.Journals);
            if (OperatingSystem.IsWindows()) new Configuration.SnapshotCompletionPreflight(instance, database, contracts).Verify(snapshot.Journals);
        }
        else if (OperatingSystem.IsWindows()) new SnapshotCompletionEvidence(instance, database, contracts, null).VerifyRecognizedAll(snapshot.Journals);
        else new OperationStateRecoveryEvidence(instance, new(instance, contracts), database).VerifyRecognizedAll(snapshot.Journals);
        var handlers = Handlers(null).ToDictionary(item => item.Kind);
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

    internal void InspectCompletedHistory(bool verifyExecution)
    {
        using var timing = StartupProfile.Measure("history.completed");
        var registry = new OperationRecoveryStore(database);
        long count = 0;
        ExceptionDispatchInfo? failure = null;
        Parallel.ForEach(Partitioner.Create(registry.ReadCompleted(), EnumerablePartitionerOptions.NoBuffering),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 1, 8) },
            () => new HistoryReadScope(instance, database, contracts, false), (snapshot, loop, scope) =>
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

    private IReadOnlyList<IJournalRecoveryHandler> Handlers(InstanceLease? executionLease) => [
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
        }, payloadRoots: roots, executionLease: executionLease, recoveryOwnership: _ownership, observer: null),
        new PreparedRecoveryHandler(instance, contracts, database, id =>
        {
            var observed = _ownership.Observe(id);
            return new(instance.InstanceId, id, observed.IsComplete, observed.State);
        }, executionLease: executionLease, observer: null),
        Payload(JournalKind.UpdateApply, executionLease), Payload(JournalKind.ExtensionApply, executionLease),
        new AssetRecoveryHandler(instance, contracts, database, _ownership.Observe)
    ];

    private PreparedPayloadHandler Payload(JournalKind kind, InstanceLease? executionLease) => new(instance, contracts, database, roots, kind, id =>
    {
        var observed = _ownership.Observe(id);
        return new(instance.InstanceId, id, observed.IsComplete, observed.State);
    }, recoveryOwnership: _ownership, executionLease: executionLease, maintenanceTrust: maintenanceTrust, observer: null);
}

public sealed class OperationStateRecoveryEvidence(RuntimeInstance instance, OperationStateStore states, NexusStateDatabase? database)
    : IRecoveryEvidence, IRecoveryPreflight
{
    public void VerifyRecognizedAll(IReadOnlyList<RegisteredJournal> registered) => VerifyRecognizedScope(registered);

    internal void VerifyRecognizedScope(IReadOnlyList<RegisteredJournal> registered)
    {
        foreach (var journal in registered)
        {
            if (states.ReadAt(journal.JournalId, journal.Revision) is { } document) VerifyAgreement(journal, document);
            else if (journal.Phase == JournalPhase.Prepared && journal.Revision == 1 && !states.Exists(journal.JournalId))
                states.VerifyReferencedPlan(journal);
            else throw new IOException("registered_journal_revision_missing");
        }
    }

    public void VerifyAll(IReadOnlyList<RegisteredJournal> registered)
    {
        foreach (var journal in registered) VerifyAgreement(journal, states.Read(journal.JournalId));
    }

    public IReadOnlyList<ResourceIsolation> ProjectAdmission(RecoveryRegistrySnapshot verified) =>
        database is not null && OperatingSystem.IsWindows()
            ? new ScopedConfigurationRecovery(instance, database, new()).Project(verified)
            : verified.Isolations;

    private static void VerifyAgreement(RegisteredJournal registered, JournalDocument document)
    {
        var root = document.Root;
        var resources = root.GetProperty("resourceKeys").EnumerateArray().Select(item => item.GetString()!).Order(StringComparer.Ordinal);
        if (registered.OperationId != root.GetProperty("operationId").GetGuid() || registered.Kind != document.Kind ||
            registered.Phase != document.Phase || registered.Revision != document.Revision || registered.PlanPath != document.PlanPath ||
            registered.PlanDigest != document.PlanDigest || !registered.ResourceKeys.SequenceEqual(resources))
            throw new IOException("journal_registry_reconciliation_required");
    }
}
