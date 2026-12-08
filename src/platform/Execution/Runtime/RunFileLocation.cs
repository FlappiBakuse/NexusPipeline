using System.Globalization;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed record RunFileLocation(Guid RunId, DateTimeOffset StartedAt, string Name, string Directory)
{
    internal string Screenshots(RuntimeInstance instance) => PhysicalPathPolicy.NormalizeWithoutLinks(
        Path.Combine(new RuntimeLayout(instance).Screenshots, Path.GetFileName(Path.GetDirectoryName(Directory))!, Path.GetFileName(Directory)));

    internal static RunFileLocation? FromJournal(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, Guid journal)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT first.run_id, first.journal_id, operation.created_at
            FROM main.execution_start_sources selected
            JOIN main.execution_start_sources first ON first.run_id=selected.run_id AND first.attempt_ordinal=1
            JOIN main.operations operation ON operation.operation_id=first.operation_id
            WHERE selected.journal_id=$journal;
            """);
        command.Parameters.AddWithValue("$journal", journal.ToString("D"));
        Guid runId, originalJournal;
        DateTimeOffset startedAt;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) return null;
            runId = Guid.ParseExact(row.GetString(0), "D");
            originalJournal = Guid.ParseExact(row.GetString(1), "D");
            startedAt = DateTimeOffset.Parse(row.GetString(2), CultureInfo.InvariantCulture);
        }
        var registered = OperationRecoveryStore.ReadJournalInside(connection, transaction, originalJournal);
        transaction.Commit();
        var first = AttemptPreparedBinding.ReadPlanMetadata(instance, contracts, registered);
        if (first.Plan.RunId != runId.ToString("D") || first.Plan.AttemptOrdinal != 1)
            throw new IOException("run_file_location_unbound");
        var definitions = new ExecutionJudgementInputs(instance, contracts).ReadBundle(first.Total);
        var title = first.Total.QueueId is { } queue
            ? definitions.Queues.Single(item => item.Id == queue).Name
            : definitions.Scripts.FirstOrDefault(item => item.Id == first.Total.Selection.FirstOrDefault()?.ScriptId)?.Name ?? "run";
        return Create(instance, runId, startedAt.ToLocalTime(), title);
    }

    internal static RunFileLocation Create(RuntimeInstance instance, Guid runId, DateTimeOffset startedAt, string name)
    {
        var date = startedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var time = startedAt.ToString("HH-mm-ss", CultureInfo.InvariantCulture);
        var folder = $"{time}_{RuntimeFileNames.DisplayPrefix(name)}_{runId.ToString("N")[..8]}";
        return new(runId, startedAt, name,
            PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(new RuntimeLayout(instance).RunLogs, date, folder)));
    }

    internal static string ArtifactStem(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        StepEvidenceBinding binding, ExecutionPlan total)
    {
        var location = FromJournal(instance, database, contracts, binding.ParentJournalId) ??
            throw new IOException("run_file_location_unbound");
        var journal = new OperationRecoveryStore(database).ReadJournal(binding.ParentJournalId);
        var current = AttemptPreparedBinding.ReadPlanMetadata(instance, contracts, journal);
        if (location.RunId != binding.RunId || current.Plan.AttemptId != binding.AttemptId.ToString("D"))
            throw new IOException("run_file_location_unbound");
        var ordinal = total.Steps.Select((step, index) => (step, index)).Single(item => item.step.StepId == binding.StepId);
        var definitions = new ExecutionJudgementInputs(instance, contracts).ReadBundle(total);
        var script = definitions.Scripts.Single(item => item.Id == ordinal.step.ScriptId);
        var account = definitions.Users.SingleOrDefault(item => item.Id == ordinal.step.UserId)?.Name ?? "system";
        var stem = FormattableString.Invariant($"a{current.Plan.AttemptOrdinal:D2}_{ordinal.index + 1:D2}_{RuntimeFileNames.DisplayPrefix(account)}_{RuntimeFileNames.DisplayPrefix(script.Name)}");
        return Path.Combine(location.Directory, stem);
    }
}
