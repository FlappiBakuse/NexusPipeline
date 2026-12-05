using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage.Recovery;

namespace NexusPipeline.Platform.Execution;

internal static class ExecutionBindingSuccesses
{
    private const string ReadableSuccesses = """
        SELECT binding_id,started_at_utc_ticks FROM main.binding_history_successes
        UNION ALL
        SELECT success.binding_id,success.started_at_utc_ticks FROM main.execution_binding_successes success
        WHERE NOT EXISTS(SELECT 1 FROM main.history_runs archived WHERE archived.run_id=success.run_id)
        """;

    internal static IReadOnlyDictionary<Guid, int> Today(NexusStateDatabase database, DateTimeOffset now)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var (start, end) = Day(now);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = $"SELECT binding_id,count(*) FROM ({ReadableSuccesses}) " +
            "WHERE started_at_utc_ticks>=$start AND started_at_utc_ticks<$end AND started_at_utc_ticks<=$now GROUP BY binding_id;";
        command.Parameters.AddWithValue("$start", start.UtcTicks); command.Parameters.AddWithValue("$end", end.UtcTicks); command.Parameters.AddWithValue("$now", now.UtcTicks);
        using var rows = command.ExecuteReader(); var result = new Dictionary<Guid, int>();
        while (rows.Read()) result.Add(Guid.ParseExact(rows.GetString(0), "D"), rows.GetInt32(1));
        return result;
    }

    internal static long CountInWindow(NexusStateDatabase database, Guid bindingId,
        (DateTimeOffset Start, DateTimeOffset End) window, DateTimeOffset observed)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        return CountInside(connection, transaction, bindingId.ToString("D"), window, observed);
    }

    internal static long CountInside(SqliteConnection connection, SqliteTransaction transaction, string bindingId,
        (DateTimeOffset Start, DateTimeOffset End) window, DateTimeOffset observed)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            $"SELECT count(*) FROM ({ReadableSuccesses}) WHERE binding_id=$binding AND started_at_utc_ticks>=$start " +
            "AND started_at_utc_ticks<$end AND started_at_utc_ticks<=$observed;");
        command.Parameters.AddWithValue("$binding", bindingId);
        command.Parameters.AddWithValue("$start", window.Start.UtcTicks);
        command.Parameters.AddWithValue("$end", window.End.UtcTicks);
        command.Parameters.AddWithValue("$observed", observed.UtcTicks);
        return (long)command.ExecuteScalar()!;
    }

    internal static (DateTimeOffset Start, DateTimeOffset End) Day(DateTimeOffset now)
    {
        var date = TimeZoneInfo.ConvertTime(now, TimeZoneInfo.Local).Date;
        return (new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(date, TimeZoneInfo.Local)),
            new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(date.AddDays(1), TimeZoneInfo.Local)));
    }

    internal static void Project(SqliteConnection connection, SqliteTransaction transaction,
        AttemptWriterState state, JournalDocument document, IReadOnlyList<JournalDocument> history)
    {
        foreach (var item in StepResultCodec.Coverage(document.Root, state.Total)
            .Where(item => item.Kind == StepCompletionKind.Collected && item.Result is not null))
        {
            var fact = ExecutionBindingRoles.Combine(document.Root, state.Total, item, state.Attempt.ExecutionPlan.Sha256);
            if (RetryDecision.ClassifyCollectedPrimary(fact) != AttemptOutcome.Succeeded) continue;
            var step = state.Total.Steps.Single(step => step.StepId == fact.StepId);
            if (step.Purpose == "initialization") continue;
            using var exists = connection.CreateCommand(); exists.Transaction = transaction;
            exists.CommandText = "SELECT EXISTS(SELECT 1 FROM main.execution_binding_successes WHERE run_id=$run AND binding_id=$binding);";
            exists.Parameters.AddWithValue("$run", state.Attempt.RunId); exists.Parameters.AddWithValue("$binding", (object?)step.BindingId ?? DBNull.Value);
            if ((long)exists.ExecuteScalar()! == 1) continue;
            if (step.BindingId is null || !AttemptTerminalEvidence.IsRestoredInside(connection, transaction,
                state with { Latest = document }, stepId: step.StepId, requireCompletedGroups: true, allowUnregistered: false)) continue;
            var started = history.First(revision => revision.Revision <= document.Revision &&
                WriterIntentCodec.ReadJobs(revision.Root, state.Total).Any(job => job.StepId == step.StepId));
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "INSERT INTO main.execution_binding_successes(run_id,binding_id,journal_id,started_at_utc_ticks) " +
                "VALUES($run,$binding,$journal,$started) ON CONFLICT(run_id,binding_id) DO NOTHING;";
            command.Parameters.AddWithValue("$run", state.Attempt.RunId); command.Parameters.AddWithValue("$binding", step.BindingId);
            command.Parameters.AddWithValue("$journal", state.Journal.JournalId.ToString("D"));
            command.Parameters.AddWithValue("$started", DateTimeOffset.Parse(started.Root.GetProperty("updatedAt").GetString()!,
                System.Globalization.CultureInfo.InvariantCulture).UtcTicks); command.ExecuteNonQuery();
        }
    }
}
