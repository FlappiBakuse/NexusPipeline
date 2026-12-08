using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

internal sealed record ConfigurationSceneResource(Guid OperationId, Guid JournalId, JournalKind Kind, ConfigurationAddress Address, string PlanPath, string PlanDigest);

internal sealed class ConfigurationSceneEvidence(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
{
    internal void VerifyRestored(Guid parentJournalId, IEnumerable<(string StepId, BlobReference Reference)> references,
        Func<string, BlobReference, int> readOrdinal)
    {
        using var reads = new HistoryReadScope(instance, database, contracts, false);
        var registry = new OperationRecoveryStore(database);
        var snapshot = registry.ReadSnapshot(parentJournalId);
        var registered = snapshot.Journals.ToDictionary(item => item.JournalId);
        var blobs = new RuntimePayloadStore(instance, contracts);
        var plans = new ConfigurationPlanCodec(instance, blobs);
        var scanner = new FileTreeScanner(SnapshotBudget.Default);
        var swap = new ScriptConfigSwapService(scanner, blobs);
        var journals = new OperationStateStore(instance, contracts);
        foreach (var (stepId, reference) in references)
        {
            using var opened = plans.OpenStructure(reference);
            var child = opened.Plan;
            var run = opened.State ?? throw new IOException("run_attempt_configuration_state_required");
            var current = registry.ReadSnapshot(parentJournalId);
            if (!ReferenceEquals(snapshot, current))
            {
                snapshot = current;
                registered = snapshot.Journals.ToDictionary(item => item.JournalId);
            }
            if (registered.TryGetValue(child.JournalId, out var member))
            {
                var resource = new ConfigurationSceneResource(child.OperationId, child.JournalId, child.Kind, run.Source.Address,
                    reference.RelativePath, reference.Sha256);
                VerifyResource(member, journals, swap, resource, installed: false, opened: opened);
                continue;
            }
            using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.configuration_run_sessions WHERE parent_journal_id=$parent AND step_id=$step AND invocation_ordinal=$invocation);";
            command.Parameters.AddWithValue("$parent", parentJournalId.ToString("D")); command.Parameters.AddWithValue("$step", stepId);
            command.Parameters.AddWithValue("$invocation", readOrdinal(stepId, reference));
            if ((long)command.ExecuteScalar()! != 0 || journals.Exists(child.JournalId) ||
                scanner.Capture(Path.Combine(Path.GetDirectoryName(child.TargetPath)!, ".nexus-" + child.JournalId.ToString("D")), default).Shape != FileObjectKind.Missing)
                throw new IOException("execution_unstarted_configuration_unverified");
            ScriptConfigSwapService.VerifyOriginal(child, scanner);
        }
    }

    internal void Verify(IReadOnlyList<ConfigurationSceneResource> resources, bool installed)
    {
        var registry = new OperationRecoveryStore(database);
        var journals = new OperationStateStore(instance, contracts);
        var scanner = new FileTreeScanner(SnapshotBudget.Default);
        var swap = new ScriptConfigSwapService(scanner, new(instance, contracts));
        foreach (var resource in resources)
            VerifyResource(registry.FindJournal(resource.JournalId), journals, swap, resource, installed, null);
    }

    private void VerifyResource(RegisteredJournal? registered, OperationStateStore journals, ScriptConfigSwapService swap,
        ConfigurationSceneResource resource, bool installed, ConfigurationPlanCodec.OpenedPlan? opened)
    {
        if (registered is null || registered.OperationId != resource.OperationId ||
            registered.Kind != resource.Kind || registered.Kind is not (JournalKind.ConfigEdit or JournalKind.ConfigExchange) ||
            registered.PlanPath != resource.PlanPath || registered.PlanDigest != resource.PlanDigest ||
            !registered.ResourceKeys.Contains(ProfileSnapshotService.Revisions.ResourceKey(resource.Address), StringComparer.Ordinal))
            throw new IOException("configuration_edit_journal_unbound");
        var physical = journals.Read(resource.JournalId);
        if (physical.Phase != registered.Phase || physical.Revision != registered.Revision || physical.PlanDigest != registered.PlanDigest ||
            !physical.Root.GetProperty("resourceKeys").EnumerateArray().Select(item => item.GetString()!).Order(StringComparer.Ordinal).SequenceEqual(registered.ResourceKeys) ||
            physical.Phase != (installed ? JournalPhase.Applied : JournalPhase.Committed))
            throw new IOException("configuration_edit_journal_not_settled");
        var binding = installed ? ConfigurationJournalBinding.Read(instance, physical, contracts, database, opened) :
            ConfigurationJournalBinding.ReadForRestoration(instance, physical, contracts, database, opened, false);
        var observed = new OperationWriterStore(database).ObserveForCurrentExecutor(resource.JournalId, null);
        if (!observed.IsComplete || observed.State != WriterState.Stopped) throw new IOException("configuration_writer_stop_unconfirmed");
        var plan = binding.Plan;
        if (installed)
        {
            var workspace = binding.Prepared ?? throw new IOException("configuration_edit_workspace_missing");
            ScriptConfigSwapService.VerifyOriginal(plan with { Before = plan.Candidate with { OriginalObjects = workspace.CandidateObjects } }, new(SnapshotBudget.Default));
        }
        else if (binding.Prepared is { } workspace)
        {
            var writers = new ConfigurationWriterObservation(instance.InstanceId, resource.JournalId, true, WriterState.Stopped);
            swap.VerifyRestored(workspace, writers, OperatingSystem.IsWindows() && ConfigurationWorkspaceCleanup.IsRetired(instance, binding));
        }
        else
        {
            if (!physical.Root.GetProperty("receipts").EnumerateArray().Any(receipt =>
                receipt.GetProperty("stepId").GetString() == "verify-no-effect" && receipt.GetProperty("effect").GetString() == "notExecuted"))
                throw new IOException("configuration_edit_no_effect_unverified");
            ScriptConfigSwapService.VerifyOriginal(plan, new(SnapshotBudget.Default));
        }
    }
}
