using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
internal sealed class AdmissionPublicationEvidence(RuntimeInstance instance, NexusStateDatabase database,
    ContractReader contracts) : IRecoveryEvidence
{
    public IReadOnlyList<ResourceIsolation> ProjectAdmission(RecoveryRegistrySnapshot verified) =>
        new ScopedConfigurationRecovery(instance, database, contracts).Project(verified);

    public void VerifyAll(IReadOnlyList<RegisteredJournal> registered)
    {
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot)
            throw new IOException("execution_admission_publication_instance_unbound");
        var registry = new OperationRecoveryStore(database);
        var snapshot = registry.ReadActiveSnapshot();
        RecoveryRegistryPolicy.Verify(snapshot);
        RequireRegistered(registered, snapshot.Journals);
        new OperationStateRecoveryEvidence(instance, new(instance, contracts), database).VerifyRecognizedScope(snapshot.Journals);
        new SnapshotCompletionPreflight(instance, database, contracts).Verify(snapshot.Journals);
        AttemptResourceClaims.VerifyScope(instance, database, contracts, snapshot.Journals);
        var after = registry.ReadActiveSnapshot();
        RecoveryRegistryPolicy.Verify(after);
        RequireRegistered(snapshot.Journals, after.Journals);
        if (snapshot.Revision != after.Revision || snapshot.IsReady != after.IsReady ||
            !snapshot.Isolations.ToHashSet().SetEquals(after.Isolations) || !snapshot.FileEffects.ToHashSet().SetEquals(after.FileEffects))
            throw new IOException("execution_admission_publication_registry_changed");
    }

    private static void RequireRegistered(IReadOnlyList<RegisteredJournal> expected, IReadOnlyList<RegisteredJournal> actual)
    {
        var byId = actual.ToDictionary(item => item.JournalId);
        if (expected.Count != actual.Count || expected.Select(item => item.JournalId).Distinct().Count() != expected.Count || expected.Any(item =>
            !byId.TryGetValue(item.JournalId, out var current) || current.OperationId != item.OperationId || current.Kind != item.Kind ||
            current.Phase != item.Phase || current.Revision != item.Revision || current.PlanPath != item.PlanPath || current.PlanDigest != item.PlanDigest ||
            !current.ResourceKeys.SequenceEqual(item.ResourceKeys)))
            throw new IOException("execution_admission_publication_registry_changed");
    }
}
