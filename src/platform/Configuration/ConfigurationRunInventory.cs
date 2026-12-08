using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

internal static class ConfigurationRunInventory
{
    internal static ImmutableArray<ConfigurationRunStatus> ReadCompletion(RuntimeInstance instance, NexusStateDatabase database,
        ContractReader contracts, RegisteredJournal parent, IReadOnlyList<RegisteredJournal> registered,
        IEnumerable<(string StepId, BlobReference Reference)> references)
    {
        var groups = ReadCompletionGroups(database, parent);
        var blobs = new RuntimePayloadStore(instance, contracts);
        var plans = new ConfigurationPlanCodec(instance, blobs);
        var expected = references.Select(item =>
        {
            var child = plans.ReadStructure(item.Reference);
            return (item.StepId, Plan: child, item.Reference);
        }).ToDictionary(item => item.Plan.JournalId);
        var covered = new HashSet<Guid>();
        var writers = new OperationWriterStore(database);
        foreach (var group in groups)
        {
            var binding = ConfigurationRunBinding.Read(instance, database, contracts, group, null);
            if (binding.ParentJournal.JournalId != parent.JournalId || binding.ParentJournal.OperationId != parent.OperationId ||
                binding.ParentJournal.Phase != parent.Phase || binding.ParentJournal.Revision != parent.Revision ||
                binding.ParentJournal.PlanDigest != parent.PlanDigest)
                throw new IOException("attempt_configuration_parent_unbound");
            foreach (var resource in group.Resources)
            {
                if (!expected.TryGetValue(resource.JournalId, out var child) || child.StepId != group.StepId ||
                    child.Plan.OperationId != resource.OperationId || child.Reference.RelativePath != resource.PlanPath ||
                    child.Reference.Sha256 != resource.PlanDigest || !covered.Add(resource.JournalId))
                    throw new IOException("attempt_configuration_membership_unbound");
                var journal = registered.Single(item => item.JournalId == resource.JournalId);
                if (journal.Phase == JournalPhase.Quarantined) throw new IOException("attempt_configuration_child_quarantined");
                if (writers.ObserveForCurrentExecutor(resource.JournalId, null) is not { IsComplete: true, State: WriterState.Stopped })
                    throw new IOException("attempt_writer_stop_unconfirmed");
                var state = new OperationStateStore(instance, contracts);
                if (!state.Exists(resource.JournalId))
                {
                    new InitialConfigurationJournal(instance, contracts, database).VerifyPreparedPlan(journal);
                    continue;
                }
                var physical = state.Read(resource.JournalId);
                if (physical.Phase == JournalPhase.Quarantined) throw new IOException("attempt_configuration_child_quarantined");
                _ = ConfigurationJournalBinding.ReadForRestoration(instance, physical, contracts, database, null, false);
            }
        }
        if (groups.IsEmpty || registered.Any(item => expected.ContainsKey(item.JournalId) && !covered.Contains(item.JournalId)))
            throw new IOException("attempt_configuration_membership_unbound");
        foreach (var journal in registered.Where(item => item.Kind == JournalKind.ConfigExchange))
        {
            var child = plans.ReadStructure(RuntimePayloadStore.PlanReference(instance, journal.PlanPath, journal.PlanDigest), out var state);
            if (child.RunState is null) continue;
            if (state is null) throw new IOException("attempt_configuration_membership_unbound");
            if (state.OwnerOperationId == parent.OperationId && (!expected.ContainsKey(journal.JournalId) || !covered.Contains(journal.JournalId)))
                throw new IOException("attempt_configuration_membership_unbound");
        }
        return groups;
    }

    private static ImmutableArray<ConfigurationRunStatus> ReadCompletionGroups(NexusStateDatabase database, RegisteredJournal parent)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT subject_id FROM main.operations WHERE operation_id=$owner AND status='accepted';";
        command.Parameters.AddWithValue("$owner", parent.OperationId.ToString("D"));
        var subject = command.ExecuteScalar() as string ?? throw new IOException("attempt_configuration_parent_operation_unbound");
        command.CommandText = "SELECT s.session_id,o.subject_id,o.operation_kind,o.status FROM main.configuration_run_sessions s " +
            "JOIN main.operations o ON o.operation_id=s.session_id WHERE s.parent_journal_id=$parent OR s.owner_operation_id=$owner LIMIT 4097;";
        command.Parameters.AddWithValue("$parent", parent.JournalId.ToString("D"));
        var ids = new List<Guid>();
        using (var rows = command.ExecuteReader())
            while (rows.Read())
            {
                if (rows.GetString(1) != subject || rows.GetString(2) != "configuration.run.begin" || ids.Count >= 4096)
                    throw new IOException("attempt_configuration_group_unbound");
                ids.Add(Guid.Parse(rows.GetString(0)));
            }
        var groups = ImmutableArray.CreateBuilder<ConfigurationRunStatus>();
        foreach (var id in ids)
        {
            var group = ConfigurationRunRows.Read(connection, transaction, id, subject)!;
            if (group.OwnerOperationId != parent.OperationId || group.ParentJournalId != parent.JournalId)
                throw new IOException("attempt_configuration_group_unbound");
            command.CommandText = "SELECT status FROM main.operations WHERE operation_id=$group;";
            command.Parameters.AddWithValue("$group", id.ToString("D"));
            if (command.ExecuteScalar() as string != (group.Phase == ConfigurationRunPhase.Prepared ? "accepted" : "completed"))
                throw new IOException("attempt_configuration_group_operation_unbound");
            command.Parameters.RemoveAt("$group");
            foreach (var resource in group.Resources)
            {
                command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.operations WHERE operation_id=$child AND subject_id=$subject " +
                    "AND operation_kind='configuration.run.resource' AND request_digest=$digest AND status=$status);";
                command.Parameters.AddWithValue("$child", resource.OperationId.ToString("D"));
                command.Parameters.AddWithValue("$subject", subject);
                command.Parameters.AddWithValue("$digest", resource.PlanDigest);
                command.Parameters.AddWithValue("$status", group.CompletionOperationId.HasValue ? "completed" : "accepted");
                if ((long)command.ExecuteScalar()! != 1) throw new IOException("attempt_configuration_child_operation_unbound");
                foreach (var key in new[] { "$child", "$subject", "$digest", "$status" }) command.Parameters.RemoveAt(key);
            }
            groups.Add(group);
        }
        return groups.ToImmutable();
    }

    internal static bool IsRestoredInside(SqliteConnection connection, SqliteTransaction transaction, RegisteredJournal parent,
        IEnumerable<(string StepId, BlobReference Reference, bool MayBeUnregistered)> references, bool requireCompletedGroups, string? stepId)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        var expected = 0; var restored = true;
        foreach (var child in references)
        {
            var plan = child.Reference;
            command.Parameters.Clear(); command.Parameters.AddWithValue("$path", plan.RelativePath); command.Parameters.AddWithValue("$digest", plan.Sha256);
            command.CommandText = "SELECT count(*) FROM main.operation_journals WHERE plan_path=$path AND plan_digest=$digest;";
            var count = (long)command.ExecuteScalar()!;
            if (child.MayBeUnregistered && count == 0) continue;
            if (count != 1) throw new IOException("attempt_configuration_membership_unbound");
            expected++;
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.configuration_run_resources r JOIN main.configuration_run_sessions s ON s.session_id=r.session_id " +
                "JOIN main.operation_journals j ON j.journal_id=r.journal_id AND j.operation_id=r.operation_id " +
                "WHERE s.owner_operation_id=$owner AND s.parent_journal_id=$parent AND s.step_id=$step " +
                "AND ($complete=0 OR (s.phase IN (2,3) AND s.writer_gate=1 AND s.closed_elapsed_milliseconds IS NOT NULL AND s.completion_operation_id IS NOT NULL)) " +
                "AND r.plan_path=$path AND r.plan_digest=$digest AND j.plan_path=$path AND j.plan_digest=$digest " +
                "AND j.phase='committed' AND j.operation_kind='configExchange');";
            command.Parameters.Clear(); command.Parameters.AddWithValue("$owner", parent.OperationId.ToString("D"));
            command.Parameters.AddWithValue("$parent", parent.JournalId.ToString("D")); command.Parameters.AddWithValue("$step", child.StepId);
            command.Parameters.AddWithValue("$path", plan.RelativePath); command.Parameters.AddWithValue("$digest", plan.Sha256);
            command.Parameters.AddWithValue("$complete", requireCompletedGroups);
            if ((long)command.ExecuteScalar()! != 1) restored = false;
        }
        command.Parameters.Clear(); command.Parameters.AddWithValue("$owner", parent.OperationId.ToString("D"));
        command.Parameters.AddWithValue("$parent", parent.JournalId.ToString("D"));
        command.Parameters.AddWithValue("$selectedStep", (object?)stepId ?? DBNull.Value);
        command.CommandText = "SELECT count(*) FROM main.configuration_run_resources r JOIN main.configuration_run_sessions s ON s.session_id=r.session_id " +
            "WHERE (s.owner_operation_id=$owner OR s.parent_journal_id=$parent) AND ($selectedStep IS NULL OR s.step_id=$selectedStep);";
        if ((long)command.ExecuteScalar()! != expected) throw new IOException("attempt_configuration_membership_unbound");
        return restored;
    }
}
