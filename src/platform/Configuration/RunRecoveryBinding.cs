using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;
using System.Collections.Immutable;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;

namespace NexusPipeline.Platform.Configuration;

internal static class RunRecoveryBinding
{
    internal static ConfigurationRunStatus? Read(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, Guid journalId)
        => Read(instance, database, contracts, journalId, out _);

    internal static ConfigurationRunStatus? Read(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, Guid journalId, out Guid runId)
    {
        runId = Guid.Empty;
        Guid sessionId; string subject;
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT s.session_id,o.subject_id FROM main.configuration_run_resources r " +
                "JOIN main.configuration_run_sessions s ON s.session_id=r.session_id JOIN main.operations o ON o.operation_id=s.session_id " +
                "WHERE r.journal_id=$journal AND o.operation_kind='configuration.run.begin';";
            command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
            using var row = command.ExecuteReader();
            if (!row.Read()) return null;
            sessionId = Guid.Parse(row.GetString(0)); subject = row.GetString(1);
            if (row.Read()) throw new IOException("configuration_run_membership_unbound");
        }
        var session = new ConfigurationRunStore(instance, database, contracts).Read(sessionId, subject)
            ?? throw new IOException("configuration_run_missing");
        runId = ConfigurationRunBinding.Read(instance, database, contracts, session, null).Evidence.RunId;
        if (!session.Resources.Any(item => item.JournalId == journalId)) throw new IOException("configuration_run_membership_unbound");
        return session;
    }
}

internal sealed record BoundRunResource(FrozenConfigurationExchange Plan, FrozenRunState State);
internal sealed record BoundConfigurationRun(RegisteredJournal ParentJournal, RunBindingEvidence Evidence,
    ImmutableArray<BoundRunResource> Resources);

internal static class ConfigurationRunBinding
{
    internal static BoundConfigurationRun Read(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, ConfigurationRunStatus session,
        RunBindingEvidence? evidence)
    {
        var registered = new OperationRecoveryStore(database).ReadSnapshot(session.ParentJournalId).Journals.ToDictionary(item => item.JournalId);
        if (!registered.TryGetValue(session.ParentJournalId, out var parentJournal) || parentJournal.Kind != JournalKind.RunAttempt ||
            parentJournal.OperationId != session.OwnerOperationId) throw new IOException("configuration_run_parent_unbound");
        if (evidence is null) evidence = RunBindingEvidence.Read(instance, database, contracts, session);
        else evidence.RequireInvocation(instance, database, session);
        var blobs = new RuntimePayloadStore(instance, contracts);
        var expected = evidence.Plans.ToHashSet();
        var resources = ImmutableArray.CreateBuilder<BoundRunResource>();
        var codec = new ConfigurationPlanCodec(instance, blobs);
        foreach (var resource in session.Resources)
        {
            var reference = RuntimePayloadStore.PlanReference(instance, resource.PlanPath, resource.PlanDigest);
            if (!expected.Remove(reference)) throw new IOException("configuration_run_parent_coverage_invalid");
            var plan = codec.ReadStructure(reference, out var state);
            if (plan.RunState is null || plan.EditPolicy is null || plan.Editor is not null || plan.PhysicalClaims.IsDefaultOrEmpty ||
                plan.Kind != JournalKind.ConfigExchange || plan.OperationId != resource.OperationId || plan.JournalId != resource.JournalId ||
                !registered.TryGetValue(resource.JournalId, out var journal) || journal.OperationId != resource.OperationId || journal.Kind != plan.Kind ||
                journal.PlanPath != resource.PlanPath || journal.PlanDigest != resource.PlanDigest ||
                !journal.ResourceKeys.Contains(ProfileSnapshotService.Revisions.ResourceKey(resource.Address), StringComparer.Ordinal))
                throw new IOException("configuration_run_resource_unbound");
            if (state is null) throw new IOException("configuration_run_resource_unbound");
            evidence.RequireResource(state, plan.TargetPath);
            if (state.Source.Address != resource.Address || state.InitialPublicationRevision != resource.ExpectedRevision || state.Source.Contract != resource.Contract ||
                state.BindingRevision != session.ExpectedBindingRevision) throw new IOException("configuration_run_baseline_unbound");
            resources.Add(new(plan, state));
        }
        if (expected.Count != 0) throw new IOException("configuration_run_parent_coverage_invalid");
        evidence.RequireSources(resources.ToDictionary(item => item.State.Source.Address, item => item.State));
        return new(parentJournal, evidence, resources.ToImmutable());
    }
}
