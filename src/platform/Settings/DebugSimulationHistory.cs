using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Media;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Settings;

internal sealed partial class DebugSimulationData
{
    private const string StepId = "step-1";
    private const int CaptureWidth = 640;
    private const int CaptureHeight = 360;
    private static readonly Lazy<Capture> Victory = new(() => DrawCapture(false));
    private static readonly Lazy<Capture> Interruption = new(() => DrawCapture(true));
    private sealed record Capture(byte[] Bytes, string Digest);
    private sealed record HistorySlot(int Script, int Day, DebugRunResult Result, DateTimeOffset Ended, bool DailyLimitSample = false);
    private sealed record HistoryJob(int Index, HistorySlot Slot, AutomationScript Script, AutomationBinding? Binding,
        AutomationUser? User, int Duration, int RetryDuration, bool Rich, string PlanDigest);
    private sealed record HistoryRun(Guid Id, AutomationScript Script, AutomationBinding? Binding, AutomationUser? User,
        string Mode, RunFileLocation Location, string ScreenshotDirectory, string PlanDigest);

    private void WriteHistory(NexusStateDatabase database, AutomationCatalog catalog)
    {
        var schedule = CreateSchedule();
        var cap = schedule.FindIndex(slot => slot.Script == 1);
        schedule[cap] = new(1, 0, DebugRunResult.Succeeded, DateTimeOffset.UtcNow, DailyLimitSample: true);
        var slots = schedule.OrderByDescending(slot => slot.Ended).ToArray();
        var bindings = catalog.Bindings.Where(binding => binding.IsEnabled).ToLookup(binding => binding.ScriptId);
        var users = catalog.Users.ToDictionary(user => user.Id);
        var plans = database.Write((_, _) => catalog.Scripts.ToDictionary(script => script.Id, script =>
            new RuntimePayloadRows(_instance).Save(RuntimeDocumentFile.Encode(new
            {
                format = "nexus.debug.history-source", version = 1, instanceId = _instance.InstanceId, scriptId = script.Id
            }), json: true)), durable: false);
        var richSlots = slots.Take(180).Concat(slots.DistinctBy(slot => slot.Script)).ToHashSet();
        var accountRotations = new int[catalog.Scripts.Length];
        var workers = new ParallelOptions { MaxDegreeOfParallelism = Math.Min(8, Environment.ProcessorCount) };
        foreach (var batch in slots.Select((slot, index) => (Slot: slot, Index: index)).Chunk(256))
        {
            var jobs = batch.Select(item =>
            {
                var slot = item.Slot;
                var script = catalog.Scripts[slot.Script];
                var owners = bindings[script.Id];
                var ownerCount = owners.Count();
                var binding = slot.DailyLimitSample ? catalog.Bindings.Single(binding => binding.Id == Id(4, DailyLimitBinding)) :
                    ownerCount == 0 ? null : owners.ElementAt(accountRotations[slot.Script]++ % ownerCount);
                var duration = script.Limits.StallTimeoutSeconds == 0 ? _random.Next(480000, 1680000) : _random.Next(145000, 420000);
                if (slot.DailyLimitSample) duration = Math.Min(duration, (int)slot.Ended.LocalDateTime.TimeOfDay.TotalMilliseconds);
                var retryDuration = slot.Result == DebugRunResult.Recovered ? _random.Next(45000, 95000) : 0;
                return new HistoryJob(item.Index, slot, script, binding, binding is null ? null : users[binding.UserId],
                    duration, retryDuration, richSlots.Contains(slot), plans[script.Id].Sha256);
            }).ToArray();
            var published = new (RunSummary Summary, string Path)[jobs.Length];
            Parallel.ForEach(Partitioner.Create(0, jobs.Length), workers, range =>
            {
                for (var index = range.Item1; index < range.Item2; index++)
                {
                    published[index] = CreateHistory(jobs[index]);
                }
            });
            database.Write((connection, transaction) =>
            {
                using var receipts = new DebugHistoryReceipts(connection, transaction);
                foreach (var item in published)
                {
                    receipts.Index(item.Summary);
                    RunSummaryArchive.Index(connection, transaction, item.Summary, item.Path);
                }
                return 0;
            }, durable: false);
        }
    }

    private List<HistorySlot> CreateSchedule()
    {
        if (!Heavy) return CreateLightSchedule();
        var slots = new List<HistorySlot>(_intent.HistoryScale);
        for (var day = 0; day < 15; day++)
        {
            var weekend = IsWeeklyDay(day);
            AddRuns(slots, 0, day, _random.Next(4) == 0 ? 2 : 1);
            AddRuns(slots, 1, day, _random.Next(2, 4));
            AddRuns(slots, 2, day, day % 5 == 4 ? 0 : _random.Next(1, 3));
            AddRuns(slots, 3, day, 1);
            AddRuns(slots, 4, day, weekend ? 1 : 0);
            AddRuns(slots, 5, day, day % 3 == 2 ? 1 : 0);
        }
        for (var script = 7; script < DebugGameProfiles.Names.Length; script++)
        {
            var days = Enumerable.Range(1, 14).ToArray();
            _random.Shuffle(days);
            foreach (var day in days.Take(_random.Next(3, 6))) AddRuns(slots, script, day, 1);
        }
        var archiveDays = _intent.HistoryScale == 600 ? 60 : 90;
        while (slots.Count < _intent.HistoryScale)
        {
            var script = _random.Next(DebugGameProfiles.Names.Length - 1);
            if (script >= 6) script++;
            var day = _random.Next(15, archiveDays);
            if (script == 4 && !IsWeeklyDay(day)) continue;
            AddRuns(slots, script, day, 1);
        }
        return slots;
    }

    private List<HistorySlot> CreateLightSchedule()
    {
        var slots = new List<HistorySlot>(35);
        AddDays(0, [1, 2, 3, 5, 7, 9, 11, 13]);
        AddDays(1, [1, 1, 2, 2, 2, 4, 4, 7, 7]);
        AddDays(2, [1, 3, 5, 7, 9, 12]);
        AddDays(3, [1, 2, 3, 4, 8, 12]);
        AddDays(4, Enumerable.Range(1, 14).Where(IsWeeklyDay).Take(3));
        AddDays(5, [2, 8, 14]);
        return slots;

        void AddDays(int script, IEnumerable<int> days)
        {
            foreach (var group in days.GroupBy(day => day)) AddRuns(slots, script, group.Key, group.Count());
        }
    }

    private bool IsWeeklyDay(int day) =>
        Today.AddDays(-day).DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday or DayOfWeek.Monday;

    private void AddRuns(List<HistorySlot> slots, int script, int day, int count)
    {
        for (var number = 0; number < count; number++)
        {
            var firstHour = script is 0 or 1 ? 7 : 12;
            var startMinute = (firstHour + 4 * number) * 60;
            var ended = EndTime(day, _random.Next(startMinute, startMinute + 180)).ToUniversalTime();
            slots.Add(new(script, day, Outcome(script, day, number), ended));
        }
    }

    private DebugRunResult Outcome(int script, int day, int number)
    {
        if (day < 15)
        {
            return (script, day, number) switch
            {
                (0, 11, 0) => DebugRunResult.DeviceUnavailable,
                (2, 3 or 9, 0) => DebugRunResult.Recovered,
                (2, 5 or 12, 0) => DebugRunResult.TimedOut,
                (2, 7, 0) => DebugRunResult.Partial,
                (3, <= 4, _) => DebugRunResult.UpdateRequired,
                (5, 8, 0) => DebugRunResult.Failed,
                (< 7, _, _) => DebugRunResult.Succeeded,
                _ => VariableOutcome(script)
            };
        }
        return script == 3 ? DebugRunResult.Succeeded : VariableOutcome(script);
    }

    private DebugRunResult VariableOutcome(int script) => _random.Next(100) switch
    {
        < 5 when script != 5 => DebugRunResult.TimedOut,
        < 9 => DebugRunResult.Failed,
        < 15 when script == 2 => DebugRunResult.Recovered,
        < 20 when script == 2 || script >= 7 && script % 4 != 1 => DebugRunResult.Partial,
        _ => DebugRunResult.Succeeded
    };

    private (RunSummary Summary, string Path) CreateHistory(HistoryJob job)
    {
        var (index, slot, script, binding, user, duration, retryDuration, rich, planDigest) = job;
        var runId = Id(11, index);
        var recovered = retryDuration != 0;
        const int retryPause = 30000;
        var started = slot.Ended.AddMilliseconds(-duration - (recovered ? retryDuration + retryPause : 0)).ToLocalTime();
        var location = RunFileLocation.Create(_instance, runId, started, script.Name);
        var run = new HistoryRun(runId, script, binding, user, slot.Day % 5 == 0 ? "manual" : "auto",
            location, location.Screenshots(_instance), planDigest);
        var attempts = new List<RunSummaryAttempt>(recovered ? 2 : 1);
        var display = new List<RecordAttemptDisplay>(attempts.Capacity);
        Directory.CreateDirectory(location.Directory);
        Directory.CreateDirectory(run.ScreenshotDirectory);
        if (recovered) AddAttempt(1, DebugRunResult.Failed, started, started.AddMilliseconds(retryDuration), retryDuration);
        AddAttempt(recovered ? 2 : 1, slot.Result, slot.Ended.AddMilliseconds(-duration), slot.Ended, duration);

        var final = attempts[^1].Facts;
        var totalDuration = (long)(slot.Ended - started).TotalMilliseconds;
        var record = new CompletedRunRecord(script.Id, user?.Id, slot.Ended, totalDuration, final, RecordDurationKind.Measured, EndTimeKind.MeasuredTerminal);
        var summary = new RunSummary(RunSummaryArchive.Format, 1, _instance.InstanceId, script.Name, started, DateOnly.FromDateTime(slot.Ended.LocalDateTime),
            record, attempts, binding is not null && final.Business == BusinessOutcome.Succeeded ? [new(binding.Id, started.UtcTicks)] : [])
        {
            Accounts = user is null ? [] : [new(user.Id, final)],
            Display = new(runId, script.Name, user?.Name, run.Mode, script.Limits.MaximumAttempts, started, display)
            {
                Steps = [new(StepId, script.Name)],
                Accounts = user is null ? [] : [new(user.Id, user.Name, [StepId])]
            }
        };
        return (summary, RunSummaryArchive.PublishDebugGeneration(_instance, summary, location));

        void AddAttempt(int ordinal, DebugRunResult result, DateTimeOffset from, DateTimeOffset to, int elapsed)
        {
            var attempt = CreateAttempt(run, index * 2 + ordinal - 1, ordinal, result, from.ToUniversalTime(), to.ToUniversalTime(), elapsed, rich);
            attempts.Add(attempt);
            display.Add(new(attempt.Facts.AttemptId, from.ToUniversalTime(), to.ToUniversalTime(), elapsed));
        }
    }

    private RunSummaryAttempt CreateAttempt(HistoryRun run, int index, int ordinal, DebugRunResult result,
        DateTimeOffset started, DateTimeOffset ended, int duration, bool rich)
    {
        var script = run.Script;
        var specialized = script.Kind == AutomationKind.Specialized;
        var (engine, business, reason) = ResultFacts(script, result);
        var facts = new AttemptFacts(run.Id, Id(12, index), ordinal, engine, business, LifecycleOutcome.Completed, RecoveryOutcome.NotRequired, reason);
        var receipt = new AttemptReceipt(Id(14, index), Id(13, index), run.PlanDigest,
            Convert.ToHexStringLower(SHA256.HashData(RuntimeDocumentFile.Encode(facts))), facts);
        var step = new ExecutionStepView(StepId, script.Id.ToString("D"), run.User?.Id.ToString("D"), run.Binding?.Id.ToString("D"), [], "restored",
            specialized ? DebugGameProfiles.Tasks(script.Order, result, running: false, script.ExtensionId) : [])
        {
            Engine = engine.ToString(), Business = business.ToString(), ReasonCode = reason, InvocationOrdinal = 1,
            HasTaskReport = specialized,
            Invocations = [new(1, engine.ToString(), business.ToString(), reason)
                { StartedAt = started, EndedAt = ended, DurationMilliseconds = duration }]
        };
        var report = new ExecutionRunView(receipt.OperationId, run.Id, facts.AttemptId, ordinal, "committed", false, [step])
        {
            Display = new("script", script.Id, script.Name, run.Mode, script.Limits.MaximumAttempts),
            Accounts = run.User is null ? [] : [new(run.User.Id, facts)]
        };
        var log = WriteLog(run, receipt, index, result, started, ended, duration, rich);
        return new(facts, report, [WriteImage(run, facts, index)]) { Logs = [log], Receipt = receipt };
    }

    private static (EngineOutcome Engine, BusinessOutcome Business, string Reason) ResultFacts(AutomationScript script, DebugRunResult result)
    {
        if (result == DebugRunResult.TimedOut) return (EngineOutcome.Failed, BusinessOutcome.Failed, "execution_step_stall_timeout");
        if (result == DebugRunResult.DeviceUnavailable) return (EngineOutcome.Failed, BusinessOutcome.Failed, "execution_engine_failed");
        if (script.Kind == AutomationKind.Specialized)
        {
            return result switch
            {
                DebugRunResult.Partial => (EngineOutcome.Succeeded, BusinessOutcome.Partial, "adapter_business_task_partial"),
                DebugRunResult.Failed or DebugRunResult.UpdateRequired => (EngineOutcome.Failed, BusinessOutcome.Failed, "adapter_business_task_failed"),
                DebugRunResult.Recovered => (EngineOutcome.Succeeded, BusinessOutcome.Succeeded, "adapter_business_verified_scope_succeeded"),
                _ => (EngineOutcome.Succeeded, BusinessOutcome.Succeeded, "adapter_business_tasks_succeeded")
            };
        }
        if (result is DebugRunResult.Failed or DebugRunResult.UpdateRequired)
            return (EngineOutcome.Failed, BusinessOutcome.Failed, script.Judgement.Language == AutomationJudgementLanguage.Keywords
                ? "judgement_keyword_failed" : "execution_business_failed");
        if (result == DebugRunResult.Partial)
            return (EngineOutcome.Succeeded, BusinessOutcome.Partial, "execution_completed");
        return (EngineOutcome.Succeeded, BusinessOutcome.Succeeded, script.Judgement.Language == AutomationJudgementLanguage.Keywords
            ? "judgement_keyword_succeeded" : "execution_business_succeeded");
    }

    private IndexedRunLog WriteLog(HistoryRun run, AttemptReceipt receipt, int index, DebugRunResult result,
        DateTimeOffset started, DateTimeOffset ended, int duration, bool rich)
    {
        var facts = receipt.Facts;
        var path = Path.Combine(run.Location.Directory, FormattableString.Invariant($"a{facts.Ordinal:D2}_01.log"));
        var relative = Path.GetRelativePath(_instance.RuntimeRoot, path).Replace('\\', '/');
        var binding = new StepEvidenceBinding(_instance.InstanceId, receipt.JournalId, receipt.OperationId, run.Id, facts.AttemptId,
            StepId, "debug-process", Id(15, index), 0, receipt.PlanDigest);
        var segment = Id(16, index);
        var (output, error, exitCode) = DebugGameProfiles.Log(run.Script.Order, result, rich, run.Script.ExtensionId);
        using var log = File.Create(path);
        using var meta = File.Create(RunLogFile.MetadataPath(path));
        RunLogFile.Append(meta, new(0, "start", 0, null, null, null, null, binding, segment, null));
        Source(ProcessOutputSource.StandardOutput);
        if (rich) Line(started, "INFO", $"{run.Script.Name} · {run.User?.Name ?? "独立运行"} · 第 {facts.Ordinal} 次尝试");
        if (result == DebugRunResult.Recovered) Line(started, "WARN", "网络已恢复，加载上次检查点并继续剩余模块");
        for (var line = 0; line < output.Length; line++)
            Line(started.AddMilliseconds(duration * (line + 1) / (output.Length + 2)), "INFO", output[line]);
        if (error is not null)
        {
            Source(ProcessOutputSource.StandardError);
            Line(ended.AddSeconds(-1), "ERROR", error);
            Source(ProcessOutputSource.StandardOutput);
        }
        Line(ended, "INFO", FormattableString.Invariant($"脚本进程结束：耗时 {duration / 1000.0:F1}s · exitCode={exitCode}"));
        var bytes = log.Position;
        RunLogFile.Append(meta, new(bytes, "end", bytes, null, null, null, null, null, null, null));
        var raw = new RawOutputReference(relative, segment, 0, bytes, 0, meta.Position, bytes, bytes, 1, bytes, 2, true, true, null, false);
        return new(new(run.Id, facts.AttemptId, StepId, RunLogRole.Main), 1, binding, raw);

        void Source(ProcessOutputSource source) =>
            RunLogFile.Append(meta, new(log.Position, "source", log.Position, source, null, null, null, null, null, null));

        void Line(DateTimeOffset time, string level, string message) =>
            log.Write(Encoding.UTF8.GetBytes(FormattableString.Invariant($"[{time.ToLocalTime():HH:mm:ss.fff}] [{level}] {message}\n")));
    }

    private IndexedRunImage WriteImage(HistoryRun run, AttemptFacts attempt, int index)
    {
        var path = Path.Combine(run.ScreenshotDirectory, FormattableString.Invariant($"a{attempt.Ordinal:D2}_01.png"));
        var capture = attempt.Business == BusinessOutcome.Succeeded ? Victory.Value : Interruption.Value;
        File.WriteAllBytes(path, capture.Bytes);
        var relative = Path.GetRelativePath(_instance.RuntimeRoot, path).Replace('\\', '/');
        return new(new(0, new(run.Id, attempt.AttemptId, StepId, Id(17, index)), RunImageOutcome.Captured, "execution_capture_frame_verified",
            CaptureWidth, CaptureHeight, capture.Digest, null, capture.Digest, capture.Digest, capture.Bytes.Length), relative);
    }

    private static Capture DrawCapture(bool interrupted)
    {
        using var buffer = new MemoryStream();
        PngScanlineEncoder.Write(buffer, CaptureWidth, CaptureHeight, (y, row) =>
        {
            for (var x = 0; x < CaptureWidth; x++)
            {
                var color = CapturePixel(x, y, interrupted);
                row[x * 4] = (byte)color;
                row[x * 4 + 1] = (byte)(color >> 8);
                row[x * 4 + 2] = (byte)(color >> 16);
            }
        }, alpha: false);
        var bytes = buffer.ToArray();
        return new(bytes, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private static int CapturePixel(int x, int y, bool interrupted)
    {
        var accent = interrupted ? 0xd27c54 : 0x53c5b4;
        if (y < 44) return x is > 22 and < 163 && y is > 16 and < 25 ? accent : 0x101925;
        if (x is > 458 and < 618 && y is > 64 and < 316)
        {
            if (x is > 475 and < 598 && y is > 92 and < 265 && (y - 92) % 42 < 8)
                return x < 493 ? accent : x < 580 ? 0x334e66 : 0x1c2c3e;
            return 0x1c2c3e;
        }
        if (x is > 24 and < 440 && y is > 64 and < 316)
        {
            if (x % 32 == 0 || y % 32 == 0) return 0x314958;
            if (x is > 110 and < 374 && y is > 116 and < 253)
            {
                if (y is > 141 and < 153 && x is > 136 and < 301) return accent;
                if (y is > 175 and < 208 && x is > 136 and < 347 && (x - 136) % 54 < 34)
                    return interrupted ? 0x703f39 : 0x2d625d;
                return 0x16232f;
            }
            return ((x / 32 + y / 32) & 1) == 0 ? 0x203849 : 0x243e4f;
        }
        return 0x111d2a;
    }
}
