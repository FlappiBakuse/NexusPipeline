using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Media;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Media;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
internal sealed partial class DebugExecutionRun
{
    private sealed record RecordedAttempt(RunSummaryAttempt Attempt, RecordAttemptDisplay Timing);

    internal RunSummary Summarize(DateTimeOffset now)
    {
        var final = _retrySource ?? RecordAttempt(now, isFinal: true);
        var attempts = _earlier.Append(final).ToArray();
        var automationId = Selection.Queue?.Id ?? _items[0].Source.Script.Id;
        var users = _items.Select(item => item.Source.User).DistinctBy(user => user.Id).ToArray();
        var singleUser = users.Length == 1 ? users[0] : null;
        var elapsed = (long)(now - _started).TotalMilliseconds;
        var record = new CompletedRunRecord(automationId, singleUser?.Id, now, elapsed, final.Attempt.Facts,
            RecordDurationKind.Measured, EndTimeKind.MeasuredTerminal);
        return new(RunSummaryArchive.Format, 1, _instance.InstanceId, _location.Name, _started,
            DateOnly.FromDateTime(now.LocalDateTime), record, attempts.Select(item => item.Attempt).ToArray(),
            _successes.Select(item => new RunSummarySuccess(item.Key, item.Value)).ToArray())
        {
            Accounts = final.Attempt.Report.Accounts,
            Display = new(Identity.RunId, _display.TargetName, singleUser?.Name, _display.Mode, _display.MaximumAttempts, _started,
                attempts.Select(item => item.Timing).ToArray())
            {
                Steps = _items.Select(item => new RecordStepDisplay(StepId(item.Source.Ordinal), item.Source.Script.Name)).ToArray(),
                Accounts = users.Select(user => new RecordAccountDisplay(user.Id, user.Name,
                    _items.Where(item => item.Source.User.Id == user.Id).Select(item => StepId(item.Source.Ordinal)).ToArray())).ToArray()
            }
        };
    }

    private RecordedAttempt RecordAttempt(DateTimeOffset now, bool isFinal)
    {
        var view = Volatile.Read(ref _view);
        var cancelled = isFinal && Stopping.IsCancellationRequested;
        var steps = view.Steps.Select(step => step.Phase is "restored" or "skipped" ? step : step with
        {
            Phase = "skipped", Engine = nameof(EngineOutcome.NotStarted), Business = nameof(BusinessOutcome.NotApplicable),
            ReasonCode = cancelled ? Cancelled : "execution_not_started"
        }).ToArray();
        var facts = MakeFacts(steps, cancelled);
        var accounts = steps.GroupBy(step => step.UserId!).Select(group =>
            new ExecutionAccountView(Guid.Parse(group.Key), AccountRecordProjection.Facts(facts, group))).ToArray();
        var report = view with { Phase = "committed", Steps = steps, Accounts = accounts, CancellationRequested = cancelled };
        var receipt = new AttemptReceipt(Identity.JournalId, Identity.OperationId, PlanDigest,
            Convert.ToHexStringLower(SHA256.HashData(RuntimeDocumentFile.Encode(facts))), facts);
        return new(new(facts, report, _images.ToArray()) { Receipt = receipt, Logs = _logs.ToArray() },
            new(Identity.AttemptId, _attemptStarted, now, (long)(now - _attemptStarted).TotalMilliseconds));
    }

    private AttemptFacts MakeFacts(ExecutionStepView[] steps, bool cancelled)
    {
        if (cancelled) return new(Identity.RunId, Identity.AttemptId, Identity.Ordinal, EngineOutcome.Cancelled,
            BusinessOutcome.Cancelled, LifecycleOutcome.Cancelled, RecoveryOutcome.NotRequired, Cancelled);
        if (_failed) return new(Identity.RunId, Identity.AttemptId, Identity.Ordinal, EngineOutcome.Failed,
            BusinessOutcome.Failed, LifecycleOutcome.Completed, RecoveryOutcome.NotRequired, "execution_failure");
        var facts = steps.Select(step => new ExecutionStepFact(step.StepId,
            Enum.TryParse<EngineOutcome>(step.Engine, out var engine) ? engine : EngineOutcome.NotStarted,
            Enum.TryParse<BusinessOutcome>(step.Business, out var business) ? business : BusinessOutcome.NotApplicable,
            step.ReasonCode ?? "execution_not_started")).ToArray();
        var failure = facts.FirstOrDefault(step => step.Business == BusinessOutcome.Failed);
        return AttemptFactsPolicy.Aggregate(Identity.RunId, Identity.AttemptId, Identity.Ordinal, facts,
            LifecycleOutcome.Completed, RecoveryOutcome.NotRequired, failure?.ReasonCode ?? "execution_business_succeeded");
    }

    private async ValueTask<StepLogs> OpenLogsAsync(ExecutionStepView step)
    {
        var logs = new StepLogs();
        try
        {
            foreach (var role in step.LogRoles) logs.Add(OpenLog(step.StepId, role));
            return logs;
        }
        catch { _ = await logs.CloseAsync().ConfigureAwait(false); throw; }
    }

    private StepLog OpenLog(string stepId, string role)
    {
        var (key, writerRole) = role switch
        {
            "preHook" => (RunLogRole.PreHook, role), "postHook" => (RunLogRole.PostHook, role), _ => (RunLogRole.Main, "process")
        };
        var binding = new StepEvidenceBinding(_instance.InstanceId, Identity.JournalId, Identity.OperationId,
            Identity.RunId, Identity.AttemptId, stepId, "debug-process", Guid.NewGuid(), 0, PlanDigest);
        var writer = _lease.LiveLogs.Register(binding, writerRole);
        try
        {
            var name = FormattableString.Invariant($"a{Identity.Ordinal:D2}_{stepId}_{role}.log");
            var recorder = new RawOutputRecorder(_instance, Path.Combine(_location.Directory, name), binding,
                readsFiles: false, decodeLines: false, maximumRecordedBytes: 65536, bindingAllowance: null, writer,
                observeLine: null, captureJudgementLog: false);
            return new(new(Identity.RunId, Identity.AttemptId, stepId, key), binding, recorder);
        }
        catch { writer.Dispose(); throw; }
    }

    private sealed record StepLog(RunLogKey Key, StepEvidenceBinding Binding, RawOutputRecorder Recorder)
    {
        internal async ValueTask<IndexedRunLog> CloseAsync()
        {
            using var recorder = Recorder;
            recorder.Complete(ProcessOutputSource.StandardOutput, true);
            recorder.Complete(ProcessOutputSource.StandardError, true);
            return new(Key, 1, Binding, await recorder.Completion.ConfigureAwait(false));
        }
    }

    private sealed class StepLogs
    {
        private readonly Dictionary<RunLogRole, StepLog> _logs = [];

        internal void Add(StepLog log) => _logs.Add(log.Key.Role, log);

        internal void Write(RunLogRole role, string message, bool error = false)
        {
            if (!_logs.TryGetValue(role, out var log)) return;
            var line = FormattableString.Invariant($"[{DateTimeOffset.Now:HH:mm:ss.fff}] [{(error ? "ERROR" : "INFO")}] {message}\n");
            _ = log.Recorder.TryWrite(error ? ProcessOutputSource.StandardError : ProcessOutputSource.StandardOutput, Encoding.UTF8.GetBytes(line));
        }

        internal Task<IndexedRunLog[]> CloseAsync() => Task.WhenAll(_logs.Values.Select(log => log.CloseAsync().AsTask()));
    }

    private ValueTask<PreviewImage> CaptureAsync(CancellationToken cancellation)
    {
        var now = DateTimeOffset.UtcNow;
        long previous, ticks;
        do
        {
            previous = Interlocked.Read(ref _lastFrame);
            ticks = Math.Max(previous + 1, now.UtcTicks);
        } while (Interlocked.CompareExchange(ref _lastFrame, ticks, previous) != previous);
        var current = Volatile.Read(ref _view).Steps;
        var completed = current.Count(step => step.Phase is "restored" or "skipped");
        return ValueTask.FromResult(Draw(new(ticks, TimeSpan.Zero), completed, current.Count, cancellation));
    }

    private IndexedRunImage ArchiveImage(ExecutionStepView step, int ordinal, DateTimeOffset now)
    {
        var frame = Draw(now, ordinal + 1, _items.Length, CancellationToken.None);
        var root = _location.Screenshots(_instance);
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, FormattableString.Invariant($"a{Identity.Ordinal:D2}_{step.StepId}.png"));
        File.WriteAllBytes(path, frame.Png.Span);
        var digest = Convert.ToHexStringLower(SHA256.HashData(frame.Png.Span));
        var relative = Path.GetRelativePath(_instance.RuntimeRoot, path).Replace('\\', '/');
        return new(new(_images.Count, new(Identity.RunId, Identity.AttemptId, step.StepId, Guid.NewGuid()), RunImageOutcome.Captured,
            "execution_capture_frame_verified", frame.Width, frame.Height, digest, null, digest, digest, frame.SizeBytes), relative);
    }

    private static PreviewImage Draw(DateTimeOffset captured, int completed, int total, CancellationToken cancellation)
    {
        const int width = 320, height = 180;
        const int accent = 0x58c6b6;
        var progress = 20 + 280 * completed / total;
        var position = 40 + (int)(captured.UtcTicks / 100000 % 240);
        using var output = new MemoryStream();
        PngScanlineEncoder.Write(output, width, height, (y, row) =>
        {
            cancellation.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x++)
            {
                var color = (x, y) switch
                {
                    (> 19 and < 300, >= 150 and < 158) => x < progress ? accent : 0x33495b,
                    (> 19 and < 300, >= 22 and < 27) => ((captured.UtcTicks >> (x - 20) / 5) & 1) != 0 ? 0x6584a4 : 0x243449,
                    _ when Math.Abs(x - position) < 15 && Math.Abs(y - 86) < 15 => accent,
                    _ when x is > 19 and < 300 && y is > 43 and < 138 => (x / 16 + y / 16) % 2 == 0 ? 0x20384a : 0x243e50,
                    _ => 0x101b29
                };
                row[x * 4] = (byte)color; row[x * 4 + 1] = (byte)(color >> 8); row[x * 4 + 2] = (byte)(color >> 16);
            }
        }, alpha: false);
        return new(width, height, output.ToArray(), captured);
    }
}
