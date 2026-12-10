using System.Collections.Immutable;
using System.Text;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Settings;

namespace NexusPipeline.Host.Control.Http;

internal enum DebugRunningScene { Mid, Retry, Finish }
internal sealed record DebugRunningState(bool Enabled, DebugRunningScene? Scene, Guid? RunId);
internal sealed record DebugRunningLog((string Message, string Source)[] Lines, bool Running)
{
    internal LiveLogFrame? Frame(long sequence, long offset)
    {
        if (sequence > Lines.Length && !Running) return null;
        var (message, source) = sequence <= Lines.Length ? Lines[checked((int)sequence - 1)]
            : ("等待当前模块返回结果，窗口帧与 OCR 识别正常", "stdout");
        var level = source == "stderr" ? "ERROR" : "INFO";
        var bytes = Encoding.UTF8.GetBytes(FormattableString.Invariant($"[{DateTimeOffset.Now:HH:mm:ss.fff}] [{level}] {message}\n"));
        return new(sequence, offset, source, null, null, bytes, false);
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class DebugRunningProjection
{
    private readonly Func<AutomationCatalog> _catalog;
    private readonly DebugExecutionSimulator? _simulation;
    private readonly object _gate = new();
    private Generation? _active;
    private bool _retiring;
    private long _revision;
    internal event Action? Changed;
    internal long Revision => Interlocked.Read(ref _revision) + (_simulation?.Revision ?? 0);
    internal DebugRunningState State { get { lock (_gate) return ReadState(); } }

    internal DebugRunningProjection(Func<AutomationCatalog> catalog, DebugExecutionSimulator? simulation)
    {
        _catalog = catalog; _simulation = simulation;
        if (simulation is not null) simulation.Changed += () => Changed?.Invoke();
    }

    private sealed record Generation(DebugRunningScene Scene, ExecutionRunView Run, TaskCompletionSource Retired);

    internal (DebugRunningState State, long Revision) Set(bool enabled, DebugRunningScene scene)
    {
        lock (_gate)
        {
            if (_retiring) throw new ControlRequestException(409, "debug_switch_busy");
            SetScene(enabled, scene);
            return (ReadState(), Revision);
        }
    }

    internal void Retire()
    {
        lock (_gate)
        {
            _retiring = true;
            SetScene(false, DebugRunningScene.Mid);
        }
    }

    internal void Resume() { lock (_gate) _retiring = false; }

    private void SetScene(bool enabled, DebugRunningScene scene)
    {
        if (!enabled && _active is null || enabled && _active?.Scene == scene) return;
        var next = enabled ? new Generation(scene, Create(scene), new(TaskCreationOptions.RunContinuationsAsynchronously)) : null;
        _active?.Retired.TrySetResult();
        _active = next;
        Interlocked.Increment(ref _revision);
        Changed?.Invoke();
    }

    internal (long Revision, IReadOnlyList<ExecutionRunView> Items) Read(string? subject = null)
    {
        var items = _simulation?.Read(subject) ?? [];
        lock (_gate) return (Revision, _active is { } active ? [.. items, active.Run] : items);
    }

    internal ExecutionRunView? Find(Guid runId, Guid attemptId, string subject)
    {
        if (_simulation?.Find(runId, attemptId, subject) is { } simulated) return simulated;
        lock (_gate) return _active?.Run is { } run && run.RunId == runId && run.AttemptId == attemptId ? run : null;
    }

    internal (DebugRunningLog Log, Task Retired)? Observe(RunLogKey key)
    {
        lock (_gate)
        {
            if (_active is not { } active || active.Run.RunId != key.RunId || active.Run.AttemptId != key.AttemptId ||
                key.Role != RunLogRole.Main) return null;
            var step = active.Run.Steps.FirstOrDefault(item => item.StepId == key.StepId);
            return step is null ? null : (Playback(active.Scene, step), active.Retired.Task);
        }
    }

    private static DebugRunningLog Playback(DebugRunningScene scene, ExecutionStepView step)
    {
        var index = step.StepId[^1] - '1';
        var (output, _, _) = DebugGameProfiles.Log(index, DebugRunResult.Succeeded, rich: true);
        if (step.Phase == "pending") return new([("等待依赖步骤完成，当前模块尚未启动", "stdout")], false);

        var lines = new List<(string Message, string Source)> { (output[0], "stdout"), (output[1], "stdout") };
        if (step.InvocationOrdinal == 2)
        {
            var (_, error, _) = DebugGameProfiles.Log(index, DebugRunResult.TimedOut, rich: true);
            lines.Add((error!, "stderr"));
            lines.Add(("第 2 次尝试：网络已恢复，重新绑定窗口并加载任务检查点", "stdout"));
        }
        var restored = step.Phase == "restored";
        lines.AddRange((restored ? output.Skip(2) : output.Skip(2).Take(2)).Select(line => (line, "stdout")));
        if (restored) lines.Add(("任务执行完毕，报告已归档 · exitCode=0", "stdout"));
        else if (scene == DebugRunningScene.Finish) lines.Add(("正在归集声骸掉落与活跃度奖励，等待客户端确认", "stdout"));
        return new(lines.ToArray(), !restored);
    }

    private DebugRunningState ReadState() => new(_active is not null, _active?.Scene, _active?.Run.RunId);

    private ExecutionRunView Create(DebugRunningScene scene)
    {
        var saved = _catalog();
        var ordered = saved.Scripts.OrderBy(script => script.Order).Take(4).ToImmutableArray();
        var scripts = Enumerable.Range(0, 4).Select(index => index < ordered.Length ? ordered[index] : null).ToImmutableArray();
        var steps = scripts.Select((script, index) => Step(scene, script, index, saved)).ToArray();
        var queue = saved.Queues.FirstOrDefault(item => item.ScriptIds.Length >= 4);
        var target = queue?.Id ?? Guid.NewGuid();
        return new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), scene == DebugRunningScene.Retry ? 2 : 1,
            scene == DebugRunningScene.Finish ? "collecting" : "running", false, steps)
        { Display = new("queue", target, "跨端日常 · 方舟、原神、崩铁与鸣潮", "manual", 3) };
    }

    private static ExecutionStepView Step(DebugRunningScene scene, AutomationScript? script, int index, AutomationCatalog catalog)
    {
        var binding = script is null ? null : catalog.Bindings.FirstOrDefault(item => item.ScriptId == script.Id && item.IsEnabled);
        var state = scene == DebugRunningScene.Finish
            ? index < 3 ? "restored" : "running"
            : index == 0 ? "restored" : index == 1 ? "running" : "pending";
        var retry = index == 1 && scene == DebugRunningScene.Retry;
        var succeeded = state == "restored";
        var tasks = DebugGameProfiles.Tasks(index, succeeded ? DebugRunResult.Succeeded : null, state == "running");
        if (script is null) tasks = [tasks[0] with { Title = $"{DebugGameProfiles.Names[index]} · {tasks[0].Title}" }, .. tasks.Skip(1)];
        var failedAt = DateTimeOffset.UtcNow.AddSeconds(-30);
        return new($"step-{index + 1}", (script?.Id ?? Guid.NewGuid()).ToString("D"), binding?.UserId.ToString("D"),
            binding?.Id.ToString("D"), index == 0 ? [] : [$"step-{index}"], state, tasks)
        {
            HasTaskReport = true, InvocationOrdinal = retry ? 2 : state == "pending" ? 0 : 1, MaximumInvocations = 3,
            Invocations = retry ? [new(1, nameof(EngineOutcome.Failed), nameof(BusinessOutcome.Failed), "execution_step_stall_timeout")
                { StartedAt = failedAt.AddMinutes(-2), EndedAt = failedAt, DurationMilliseconds = 120000 }] : [],
            Engine = succeeded ? nameof(EngineOutcome.Succeeded) : state == "running" ? nameof(EngineOutcome.Running) : nameof(EngineOutcome.NotStarted),
            Business = succeeded ? nameof(BusinessOutcome.Succeeded) : nameof(BusinessOutcome.Unverified),
            ReasonCode = succeeded ? "adapter_business_tasks_succeeded" : state == "running" ? "execution_output_unverified" : "execution_not_started"
        };
    }
}
