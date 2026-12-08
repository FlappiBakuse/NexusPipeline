using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Configuration;

public sealed class OperationStateRecoveryEvidence(RuntimeInstance instance, OperationStateStore states, NexusStateDatabase? database)
    : IRecoveryEvidence, IRecoveryPreflight
{
    public void VerifyRecognizedAll(IReadOnlyList<RegisteredJournal> registered) => VerifyRecognizedScope(registered);

    internal void VerifyRecognizedScope(IReadOnlyList<RegisteredJournal> registered)
    {
        foreach (var journal in registered)
        {
            if (states.ReadAt(journal.JournalId, journal.Revision) is { } document) VerifyAgreement(journal, document);
            else if (journal.Kind != JournalKind.RunAttempt && journal.Phase == JournalPhase.Prepared && journal.Revision == 1 && !states.Exists(journal.JournalId))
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
