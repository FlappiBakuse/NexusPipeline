using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed record RunSummaryAttempt(AttemptFacts Facts, ExecutionRunView Report, IReadOnlyList<IndexedRunImage> Media)
{
    public AttemptReceipt? Receipt { get; init; }
    public IReadOnlyList<IndexedRunLog> Logs { get; init; } = [];
}
internal sealed record RunSummarySuccess(Guid BindingId, long StartedAtUtcTicks);
internal sealed record RunSummary(string Format, int Version, Guid InstanceId, string Name,
    DateTimeOffset StartedAt, DateOnly EndDate, CompletedRunRecord Record,
    IReadOnlyList<RunSummaryAttempt> Attempts, IReadOnlyList<RunSummarySuccess> BindingSuccesses)
{
    public IReadOnlyList<ExecutionAccountView> Accounts { get; init; } = [];
    public RecordDisplay? Display { get; init; }
    public DateTimeOffset? HistoryRetiredAt { get; init; }
    public IReadOnlyList<RunJudgement> Judgements { get; init; } = [];
    public IReadOnlyList<RetirementContentKind> RetiredMedia { get; init; } = [];
}

internal static class RunSummaryArchive
{
    internal const string Format = "nexus.execution.run-summary";
    private const long MaximumBytes = 256 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new CanonicalStringEnumConverter(null) }
    };

    [SupportedOSPlatform("windows")]
    internal static RunSummary Capture(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        AttemptReceipt final, CompletedRunRecord record, IReadOnlyList<ExecutionStepView> bindings)
    {
        var location = RunFileLocation.FromJournal(instance, database, contracts, final.JournalId) ?? throw Invalid();
        var receipts = new List<AttemptReceipt>();
        var successes = new List<RunSummarySuccess>();
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
        using (var transaction = DatabaseConnections.BeginRead(connection))
        {
            var attemptIds = new List<Guid>();
            using var command = DatabaseConnections.Command(connection, transaction,
                "SELECT attempt_id FROM main.attempt_receipts WHERE run_id=$run ORDER BY ordinal LIMIT 100;");
            command.Parameters.AddWithValue("$run", final.Facts.RunId.ToString("D"));
            using (var rows = command.ExecuteReader())
                while (rows.Read()) attemptIds.Add(Guid.ParseExact(rows.GetString(0), "D"));
            foreach (var attemptId in attemptIds)
                receipts.Add(AttemptReceiptStore.ReadInside(connection, transaction, attemptId) ?? throw Invalid());
            command.CommandText = "SELECT binding_id,started_at_utc_ticks FROM main.execution_binding_successes WHERE run_id=$run ORDER BY binding_id;";
            using (var rows = command.ExecuteReader())
                while (rows.Read()) successes.Add(new(Guid.ParseExact(rows.GetString(0), "D"), rows.GetInt64(1)));
            transaction.Commit();
        }
        if (receipts.Count != final.Facts.Ordinal || receipts[^1] != final || final.Facts != record.FinalAttempt) throw Invalid();
        var reader = new ExecutionLogReader(instance, database, contracts);
        var attempts = receipts.Select(receipt => new RunSummaryAttempt(receipt.Facts,
            reader.ReadReport(receipt.Facts.RunId, receipt.Facts.AttemptId),
            RunImageIndex.Read(instance, receipt.Facts.RunId, receipt.Facts.AttemptId))
            { Receipt = receipt, Logs = RunLogIndex.ReadAttempt(instance, receipt.Facts.RunId, receipt.Facts.AttemptId) }).ToArray();
        return new(Format, 1, instance.InstanceId, location.Name, location.StartedAt,
            DateOnly.FromDateTime(record.EndedAt.ToLocalTime().Date), record, attempts, successes)
            {
                Display = new RecordDisplayReader(instance, database, contracts).Capture(record),
                Accounts = bindings.Where(step => step.UserId is not null).GroupBy(step => step.UserId)
                    .Select(group => new ExecutionAccountView(Guid.Parse(group.Key!), AccountRecordProjection.Facts(record.FinalAttempt, group))).ToArray(),
                Judgements = RunJudgementStore.ReadRun(instance, record.FinalAttempt.RunId)
            };
    }

    internal static string Publish(RuntimeInstance instance, RunSummary summary)
    {
        Require(instance, summary);
        var location = RunFileLocation.Create(instance, summary.Record.FinalAttempt.RunId, summary.StartedAt, summary.Name);
        Directory.CreateDirectory(location.Directory);
        return Write(instance, summary, location);
    }

    internal static string PublishDebugGeneration(RuntimeInstance instance, RunSummary summary, RunFileLocation location)
    {
        Require(instance, summary);
        if (summary.Record.FinalAttempt.RunId != location.RunId || summary.StartedAt != location.StartedAt ||
            summary.Name != location.Name) throw Invalid();
        // A fresh debug generation is invisible until its indexes and active state are published.
        // Interrupted generations are discarded before publication resumes.
        var path = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(location.Directory, "run.json"));
        WriteDocument(path, summary);
        return Path.GetRelativePath(instance.RuntimeRoot, path).Replace('\\', '/');
    }

    private static string Write(RuntimeInstance instance, RunSummary summary, RunFileLocation location)
    {
        var path = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(location.Directory, "run.json"));
        if (File.Exists(path))
        {
            var previous = Read(instance, path);
            if (previous.Record.FinalAttempt.RunId != location.RunId) throw Invalid();
            summary = summary with
            {
                RetiredMedia = previous.RetiredMedia.Union(summary.RetiredMedia).ToArray(),
                Accounts = summary.Accounts.Count == 0 ? previous.Accounts : summary.Accounts,
                HistoryRetiredAt = previous.HistoryRetiredAt ?? summary.HistoryRetiredAt
            };
        }
        var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            WriteDocument(staging, summary);
            File.Move(staging, path, overwrite: true);
            return Path.GetRelativePath(instance.RuntimeRoot, path).Replace('\\', '/');
        }
        finally { if (File.Exists(staging)) File.Delete(staging); }
    }

    private static void WriteDocument(string path, RunSummary summary)
    {
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
        JsonSerializer.Serialize(output, summary, Json);
        output.WriteByte((byte)'\n');
        if (output.Position > MaximumBytes) throw Invalid();
    }

    internal static IEnumerable<(RunSummary Summary, string Relative)> ReadForRebuild(RuntimeInstance instance, CancellationToken stopping)
    {
        var root = new RuntimeLayout(instance).RunLogs;
        if (!Directory.Exists(root)) yield break;
        foreach (var day in Directory.EnumerateDirectories(PhysicalPathPolicy.NormalizeWithoutLinks(root)))
        {
            stopping.ThrowIfCancellationRequested();
            if (!DateOnly.TryParseExact(Path.GetFileName(day), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
                (File.GetAttributes(day) & FileAttributes.ReparsePoint) != 0) continue;
            foreach (var directory in Directory.EnumerateDirectories(day))
            {
                stopping.ThrowIfCancellationRequested();
                if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) continue;
                var path = Path.Combine(directory, "run.json");
                if (!File.Exists(path)) continue;
                RunSummary summary;
                try { summary = Read(instance, path); }
                catch (Exception error) when (error is IOException or JsonException or ArgumentException or UnauthorizedAccessException) { continue; }
                yield return (summary, Path.GetRelativePath(instance.RuntimeRoot, path).Replace('\\', '/'));
            }
        }
    }

    internal static ExecutionRunView ReadReport(RuntimeInstance instance, Guid runId, Guid attemptId)
    {
        if (runId == Guid.Empty || attemptId == Guid.Empty) throw Invalid();
        var summary = ReadIndexed(instance, runId) ?? throw new IOException("record_execution_history_unavailable");
        return summary.Attempts.SingleOrDefault(attempt => attempt.Facts.AttemptId == attemptId)?.Report ?? throw Invalid();
    }

    internal static RunSummary? ReadIndexed(RuntimeInstance instance, Guid runId)
    {
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        using var command = DatabaseConnections.Command(connection, null, "SELECT relative_path FROM history_runs WHERE run_id=$run;");
        command.Parameters.AddWithValue("$run", runId.ToString("D"));
        if (command.ExecuteScalar() is not string relative) return null;
        var parts = relative.Split('/');
        if (parts is not ["data", "logs", "runs", var date, var directory, "run.json"] ||
            !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            !RuntimeFileNames.IsLeaf(directory)) throw Invalid();
        var path = Path.Combine(new RuntimeLayout(instance).RunLogs, date, directory, "run.json");
        var summary = Read(instance, path);
        if (summary.Record.FinalAttempt.RunId != runId) throw Invalid();
        return summary;
    }

    internal static void Index(SqliteConnection connection, SqliteTransaction transaction, RunSummary summary, string relative)
    {
        var run = summary.Record.FinalAttempt.RunId.ToString("D");
        using var runRow = DatabaseConnections.Command(connection, transaction, """
            INSERT INTO history_runs(run_id,started_at,relative_path,outcome,summary_json)
            VALUES($run,$start,$path,$outcome,$summary)
            ON CONFLICT(run_id) DO UPDATE SET started_at=excluded.started_at,relative_path=excluded.relative_path,
                outcome=excluded.outcome,summary_json=excluded.summary_json;
            """);
        runRow.Parameters.AddWithValue("$run", run);
        runRow.Parameters.AddWithValue("$start", Timestamp(summary.StartedAt));
        runRow.Parameters.AddWithValue("$path", relative);
        runRow.Parameters.AddWithValue("$outcome", summary.Record.FinalAttempt.Business.ToString());
        runRow.Parameters.AddWithValue("$summary", JsonSerializer.Serialize(summary.Record, Json));
        runRow.ExecuteNonQuery();
        RunRecordStore.PublishInside(connection, transaction, summary.Record);
        using (var retire = DatabaseConnections.Command(connection, transaction,
            "UPDATE main.run_records SET history_retired_at_utc_ticks=$when WHERE run_id=$run AND $when IS NOT NULL;"))
        {
            retire.Parameters.AddWithValue("$when", (object?)summary.HistoryRetiredAt?.UtcTicks ?? DBNull.Value);
            retire.Parameters.AddWithValue("$run", run);
            retire.ExecuteNonQuery();
        }
        foreach (var archivedAccount in summary.Accounts)
        {
            var facts = archivedAccount.Facts;
            using var item = DatabaseConnections.Command(connection, transaction, """
                INSERT INTO main.account_run_records VALUES($ended,$run,$user,$engine,$business,$lifecycle,$reason)
                ON CONFLICT(run_id,user_id) DO NOTHING;
                """);
            item.Parameters.AddWithValue("$ended", summary.Record.EndedAt.UtcTicks);
            item.Parameters.AddWithValue("$run", run);
            item.Parameters.AddWithValue("$user", archivedAccount.UserId.ToString("D"));
            item.Parameters.AddWithValue("$engine", (int)facts.Engine);
            item.Parameters.AddWithValue("$business", (int)facts.Business);
            item.Parameters.AddWithValue("$lifecycle", (int)facts.Lifecycle);
            item.Parameters.AddWithValue("$reason", facts.ReasonCode);
            item.ExecuteNonQuery();
        }
        foreach (var judgement in summary.Judgements) RunJudgementStore.Index(connection, transaction, judgement);
        foreach (var attempt in summary.Attempts)
        {
            foreach (var log in attempt.Logs) RunLogIndex.Index(connection, transaction, log);
            foreach (var image in attempt.Media) RunImageIndex.Index(connection, transaction, image);
        }
        foreach (var kind in summary.RetiredMedia) RunMediaRetention.MarkInside(connection, transaction,
            summary.Record.FinalAttempt.RunId, kind);
        using var steps = DatabaseConnections.Command(connection, transaction, "DELETE FROM history_steps WHERE run_id=$run;");
        steps.Parameters.AddWithValue("$run", run);
        steps.ExecuteNonQuery();
        steps.CommandText = "INSERT INTO history_steps VALUES($run,$attempt,$step,$account,$binding,$result);";
        var attemptNumber = steps.Parameters.Add("$attempt", SqliteType.Integer);
        var stepNumber = steps.Parameters.Add("$step", SqliteType.Integer);
        var account = steps.Parameters.Add("$account", SqliteType.Text);
        var stepBinding = steps.Parameters.Add("$binding", SqliteType.Text);
        var result = steps.Parameters.Add("$result", SqliteType.Text);
        foreach (var attempt in summary.Attempts)
        {
            attemptNumber.Value = attempt.Facts.Ordinal;
            for (var index = 0; index < attempt.Report.Steps.Count; index++)
            {
                var step = attempt.Report.Steps[index];
                stepNumber.Value = index + 1;
                account.Value = (object?)step.UserId ?? DBNull.Value;
                stepBinding.Value = (object?)step.BindingId ?? DBNull.Value;
                result.Value = step.Business ?? BusinessOutcome.Unverified.ToString();
                steps.ExecuteNonQuery();
            }
        }
        using var binding = DatabaseConnections.Command(connection, transaction, """
            INSERT INTO binding_latest_results VALUES($binding,$user,$script,$run,$ended,$tone,$reason)
            ON CONFLICT(binding_id,user_id,script_id) DO UPDATE SET run_id=excluded.run_id,
                ended_at_utc_ticks=excluded.ended_at_utc_ticks,tone=excluded.tone,reason=excluded.reason
            WHERE (excluded.ended_at_utc_ticks,excluded.run_id)>=(binding_latest_results.ended_at_utc_ticks,binding_latest_results.run_id);
            """);
        binding.Parameters.AddWithValue("$run", run);
        binding.Parameters.AddWithValue("$ended", summary.Record.EndedAt.UtcTicks);
        var bindingId = binding.Parameters.Add("$binding", SqliteType.Text);
        var user = binding.Parameters.Add("$user", SqliteType.Text);
        var script = binding.Parameters.Add("$script", SqliteType.Text);
        var tone = binding.Parameters.Add("$tone", SqliteType.Text);
        var reason = binding.Parameters.Add("$reason", SqliteType.Text);
        var selected = BindingRecordProjection.Select(summary.Attempts[^1].Report.Steps,
            summary.Attempts.Reverse().Skip(1).Select(item => item.Report.Steps), includeUnbound: true);
        IndexScripts(connection, transaction, summary.Record.FinalAttempt, run, selected);
        foreach (var entry in BindingRecordProjection.Latest(selected))
        {
            bindingId.Value = Guid.Parse(entry.BindingId!).ToString("D");
            user.Value = Guid.Parse(entry.UserId!).ToString("D");
            script.Value = Guid.Parse(entry.ScriptId).ToString("D");
            tone.Value = BindingRecordProjection.Tone(entry);
            reason.Value = BindingRecordProjection.Reason(entry);
            binding.ExecuteNonQuery();
        }
        using var success = DatabaseConnections.Command(connection, transaction, """
            INSERT INTO binding_history_successes VALUES($run,$binding,$started)
            ON CONFLICT(run_id,binding_id) DO UPDATE SET started_at_utc_ticks=excluded.started_at_utc_ticks;
            """);
        success.Parameters.AddWithValue("$run", run);
        var succeededBinding = success.Parameters.Add("$binding", SqliteType.Text);
        var started = success.Parameters.Add("$started", SqliteType.Integer);
        foreach (var item in summary.BindingSuccesses)
        {
            succeededBinding.Value = item.BindingId.ToString("D");
            started.Value = item.StartedAtUtcTicks;
            success.ExecuteNonQuery();
        }
    }

    private static void IndexScripts(SqliteConnection connection, SqliteTransaction transaction, AttemptFacts facts,
        string run, IReadOnlyList<ExecutionStepView> selected)
    {
        DatabaseConnections.Execute(connection, transaction, "DELETE FROM main.script_run_records WHERE run_id=$0;", run);
        using var insert = DatabaseConnections.Command(connection, transaction, """
            INSERT INTO main.script_run_records(run_id,script_id,business_outcome) VALUES($run,$script,$business);
            """);
        insert.Parameters.AddWithValue("$run", run);
        var script = insert.Parameters.Add("$script", SqliteType.Text);
        var business = insert.Parameters.Add("$business", SqliteType.Integer);
        foreach (var group in selected.Where(step => step.Phase == "collected").GroupBy(step => Guid.ParseExact(step.ScriptId, "D")))
        {
            script.Value = group.Key.ToString("D");
            business.Value = (int)AccountRecordProjection.Facts(facts, group).Business;
            insert.ExecuteNonQuery();
        }
    }

    internal static RunSummary Read(RuntimeInstance instance, string path)
    {
        using var input = new FileStream(PhysicalPathPolicy.NormalizeWithoutLinks(path), FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 65536);
        if (input.Length is < 1 or > MaximumBytes) throw Invalid();
        var summary = JsonSerializer.Deserialize<RunSummary>(input, Json) ?? throw Invalid();
        Require(instance, summary);
        var location = RunFileLocation.Create(instance, summary.Record.FinalAttempt.RunId, summary.StartedAt, summary.Name);
        if (!StringComparer.OrdinalIgnoreCase.Equals(path, Path.Combine(location.Directory, "run.json"))) throw Invalid();
        return summary;
    }

    private static void Require(RuntimeInstance instance, RunSummary summary)
    {
        if (summary.Format != Format || summary.Version != 1 || summary.InstanceId != instance.InstanceId ||
            summary.StartedAt == default || summary.Name is not { Length: > 0 and <= 256 } || summary.Record is null ||
            summary.Attempts is not { Count: >= 1 and <= 99 } || summary.BindingSuccesses is null) throw Invalid();
        summary.Record.Validate();
        var final = summary.Record.FinalAttempt;
        if (summary.Attempts.Count != final.Ordinal || summary.Attempts[^1]?.Facts != final ||
            summary.EndDate < DateOnly.FromDateTime(summary.StartedAt.Date) || summary.BindingSuccesses.Any(item => item is null ||
                item.BindingId == Guid.Empty || item.StartedAtUtcTicks is <= 0 or > 3155378975999999999L) ||
            summary.BindingSuccesses.DistinctBy(item => item.BindingId).Count() != summary.BindingSuccesses.Count) throw Invalid();
        for (var index = 0; index < summary.Attempts.Count; index++)
        {
            var attempt = summary.Attempts[index];
            if (attempt?.Report?.Steps is null || attempt.Facts is null || attempt.Media is null || attempt.Logs is null ||
                attempt.Receipt is { } receipt && receipt.Facts != attempt.Facts ||
                attempt.Facts.RunId != final.RunId || attempt.Facts.Ordinal != index + 1 || attempt.Facts.AttemptId == Guid.Empty ||
                attempt.Report.RunId != final.RunId || attempt.Report.AttemptId != attempt.Facts.AttemptId ||
                attempt.Report.Ordinal != attempt.Facts.Ordinal || attempt.Report.Phase != "committed" ||
                attempt.Report.Steps.Any(step => step is null || step.ScriptId is null || !OptionalId(step.ScriptId) ||
                    !OptionalId(step.UserId) || !OptionalId(step.BindingId))) throw Invalid();
            foreach (var log in attempt.Logs)
            {
                RunLogIndex.Require(log);
                if (log.Binding.InstanceId != instance.InstanceId || log.Key.RunId != final.RunId ||
                    log.Key.AttemptId != attempt.Facts.AttemptId || !attempt.Report.Steps.Any(step => step.StepId == log.Key.StepId))
                    throw Invalid();
            }
            foreach (var image in attempt.Media)
            {
                RunImageIndex.Require(image);
                if (image.Item.Key.RunId != final.RunId || image.Item.Key.AttemptId != attempt.Facts.AttemptId ||
                    !attempt.Report.Steps.Any(step => step.StepId == image.Item.Key.StepId)) throw Invalid();
            }
        }
        if (summary.Judgements is null || summary.RetiredMedia is null || summary.Accounts is null ||
            summary.Accounts.Any(account => account is null || account.UserId == Guid.Empty || account.Facts?.RunId != final.RunId) ||
            summary.RetiredMedia.Any(kind => !Enum.IsDefined(kind)) ||
            summary.RetiredMedia.Distinct().Count() != summary.RetiredMedia.Count) throw Invalid();
        var byAttempt = summary.Attempts.ToDictionary(item => item.Facts.AttemptId);
        var jobs = new HashSet<(Guid, string)>();
        foreach (var judgement in summary.Judgements)
        {
            if (judgement is null) throw Invalid();
            RunJudgementStore.Require(judgement);
            var binding = judgement.Binding;
            if (binding.RunId != final.RunId || binding.InstanceId != summary.InstanceId ||
                !jobs.Add((binding.AttemptId, binding.JobName)) ||
                !byAttempt.TryGetValue(binding.AttemptId, out var attempt) ||
                !attempt.Report.Steps.Any(step => step.StepId == binding.StepId)) throw Invalid();
        }
    }

    private static bool OptionalId(string? value) => value is null || Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty;
    private static string Timestamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
    private static IOException Invalid() => new("execution_run_summary_invalid");
}

internal static class RunHistoryRebuild
{
    internal static async Task RebuildHistoryAsync(this NexusStateDatabase state, CancellationToken stopping)
    {
        if (!state.HistoryRebuildPending) return;
        foreach (var (summary, path) in RunSummaryArchive.ReadForRebuild(state.Instance, stopping))
        {
            state.Write((connection, transaction) =>
            {
                RunSummaryArchive.Index(connection, transaction, summary, path);
                return 0;
            }, false);
            await Task.Yield();
        }
        stopping.ThrowIfCancellationRequested();
        state.CompleteHistoryRebuild();
    }
}
