using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed record RunJudgement(StepEvidenceBinding Binding, long Generation, BusinessJudgementDecision? Decision, string? Diagnostic);

internal static class RunJudgementStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static void Write(RuntimeInstance instance, RunJudgement judgement)
    {
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: false);
        using var transaction = connection.BeginTransaction();
        Index(connection, transaction, judgement);
        transaction.Commit();
    }

    internal static void Index(SqliteConnection connection, SqliteTransaction transaction, RunJudgement judgement)
    {
        Require(judgement);
        using var command = DatabaseConnections.Command(connection, transaction, """
            INSERT INTO run_judgements VALUES ($run,$attempt,$job,$json)
            ON CONFLICT(run_id,attempt_id,job_name) DO UPDATE SET judgement_json=excluded.judgement_json
            WHERE run_judgements.judgement_json=excluded.judgement_json;
            """);
        Bind(command, judgement.Binding);
        command.Parameters.AddWithValue("$json", JsonSerializer.Serialize(judgement, Json));
        if (command.ExecuteNonQuery() != 1) throw Invalid();
    }

    internal static RunJudgement? Read(RuntimeInstance instance, StepEvidenceBinding binding)
    {
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        using var command = DatabaseConnections.Command(connection, null, """
            SELECT judgement_json FROM run_judgements WHERE run_id=$run AND attempt_id=$attempt AND job_name=$job;
            """);
        Bind(command, binding);
        if (command.ExecuteScalar() is not string json) return null;
        var judgement = Decode(json);
        return judgement.Binding == binding ? judgement : throw Invalid();
    }

    internal static IReadOnlyList<RunJudgement> ReadRun(RuntimeInstance instance, Guid runId)
    {
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        using var command = DatabaseConnections.Command(connection, null, """
            SELECT judgement_json FROM run_judgements WHERE run_id=$run ORDER BY attempt_id, job_name;
            """);
        command.Parameters.AddWithValue("$run", runId.ToString("D"));
        using var rows = command.ExecuteReader();
        var judgements = new List<RunJudgement>();
        while (rows.Read())
        {
            var judgement = Decode(rows.GetString(0));
            if (judgement.Binding.RunId != runId || judgement.Binding.InstanceId != instance.InstanceId) throw Invalid();
            judgements.Add(judgement);
        }
        return judgements;
    }

    internal static void Require(RunJudgement judgement)
    {
        if (judgement.Binding is null || judgement.Generation is < 0 or > 4095 ||
            judgement.Diagnostic is { } diagnostic && (diagnostic.Length is < 1 or > 80 ||
                diagnostic.Any(character => character is not (>= 'a' and <= 'z' or '_'))))
            throw Invalid();
        if (judgement.Decision is { } decision && (judgement.Generation == 0 ||
            decision.Outcome is not (BusinessOutcome.Succeeded or BusinessOutcome.Partial or BusinessOutcome.Failed) ||
            decision.ReasonCode != "judgement_script_" + decision.Outcome.ToString().ToLowerInvariant() ||
            decision.Reason is null || decision.Reason.Length > 4096 ||
            decision.Outcome == BusinessOutcome.Partial && string.IsNullOrWhiteSpace(decision.Reason)))
            throw Invalid();
    }

    private static RunJudgement Decode(string json)
    {
        var judgement = JsonSerializer.Deserialize<RunJudgement>(json, Json) ?? throw Invalid();
        Require(judgement);
        return judgement;
    }

    private static void Bind(SqliteCommand command, StepEvidenceBinding binding)
    {
        command.Parameters.AddWithValue("$run", binding.RunId.ToString("D"));
        command.Parameters.AddWithValue("$attempt", binding.AttemptId.ToString("D"));
        command.Parameters.AddWithValue("$job", binding.JobName);
    }

    private static IOException Invalid() => new("execution_judgement_result_unbound");
}
