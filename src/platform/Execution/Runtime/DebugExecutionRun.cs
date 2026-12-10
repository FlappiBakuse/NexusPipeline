using System.Runtime.Versioning;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
internal sealed partial class DebugExecutionRun : IDisposable
{
    private const string Cancelled = "execution_cancelled";
    private readonly RuntimeInstance _instance;
    private readonly InstanceLease _lease;
    private readonly ExecutionLiveMedia _media;
    private readonly Action _changed;
    private readonly ExecutionItemExplanation[] _items;
    private readonly IReadOnlyDictionary<Guid, DebugAdapterPlan> _adapters;
    private readonly HashSet<Guid> _bindings;
    private readonly RunFileLocation _location;
    private readonly DateTimeOffset _started;
    private readonly CancellationTokenSource _stopping = new();
    private readonly List<RecordedAttempt> _earlier = [];
    private readonly List<IndexedRunLog> _logs = [];
    private readonly List<IndexedRunImage> _images = [];
    private readonly Dictionary<Guid, long> _successes = [];
    private readonly ExecutionRunDisplay _display;
    private ExecutionLiveMedia.Step? _preview;
    private RecordedAttempt? _retrySource;
    private ExecutionRunView _view;
    private string? _digest;
    private DateTimeOffset _attemptStarted;
    private bool _waiting, _sealed, _failed;
    private long _lastFrame;

    internal DebugExecutionRun(RuntimeInstance instance, InstanceLease lease, ExecutionLiveMedia media,
        DebugExecutionOperations.Attempt identity, string subject, ExecutionPlanExplanation explanation,
        DateTimeOffset now, bool automatic, Action changed, IReadOnlyDictionary<Guid, DebugAdapterPlan> adapters)
    {
        _instance = instance; _lease = lease; _media = media; Identity = identity; Subject = subject;
        Selection = explanation.Selection; _changed = changed; _adapters = adapters;
        _items = explanation.Items.ToArray(); _started = now.ToLocalTime(); _attemptStarted = now;
        _bindings = _items.Where(item => item.Disposition == ExecutionExplanationDisposition.Runnable)
            .Select(item => item.Source.Binding.Id).ToHashSet();
        var first = _items.First(item => item.Disposition == ExecutionExplanationDisposition.Runnable).Source;
        ScriptOrder = first.Script.Order;
        var maximum = Selection.Request.Target is ProjectInitializationTarget ? 1 : _items
            .Where(item => item.Disposition == ExecutionExplanationDisposition.Runnable)
            .Min(item => item.Source.Script.Limits.MaximumAttempts);
        Automatic = automatic;
        _display = ExecutionRunDisplay.From(Selection, maximum, automatic);
        _location = RunFileLocation.Create(instance, identity.RunId, _started, _display.TargetName);
        _view = NewView();
    }

    internal DebugExecutionOperations.Attempt Identity { get; private set; }
    internal string Subject { get; }
    internal ExecutionSelection Selection { get; }
    internal int ScriptOrder { get; }
    internal bool Automatic { get; }
    internal Task Work { get; set; } = Task.CompletedTask;
    internal CancellationToken Stopping => _stopping.Token;
    internal bool Waiting => _waiting;
    internal bool CanRetry => Identity.Ordinal < _display.MaximumAttempts;
    internal bool CanCancel => !_sealed && !_stopping.IsCancellationRequested;
    internal IReadOnlyList<Guid> OperationIds => [.. _earlier.Select(item => item.Attempt.Report.OperationId), Identity.OperationId];
    private string PlanDigest => _digest ?? throw new IOException("debug_execution_plan_unbound");

    internal ExecutionRunView Read(string? subject) => WithAuthority(Volatile.Read(ref _view), subject);

    internal bool Overlaps(ExecutionPlanExplanation plan) => plan.Items.Any(item =>
        item.Disposition == ExecutionExplanationDisposition.Runnable && _bindings.Contains(item.Source.Binding.Id));

    internal ExecutionRunView? Find(Guid attemptId, string subject) => Identity.AttemptId == attemptId ? Read(subject) :
        _earlier.FirstOrDefault(item => item.Attempt.Facts.AttemptId == attemptId)?.Attempt.Report;

    internal void Cancel() { _stopping.Cancel(); _changed(); }
    internal void Fail() => _failed = true;
    internal void Seal() { _sealed = true; _waiting = false; }

    internal IReadOnlyList<NotificationRoute> NotificationRoutes() =>
        NotificationRoutingPolicy.Select(Selection.Queue, _items.Select(item => item.Source.Binding).DistinctBy(binding => binding.Id).ToArray());

    internal void WaitForRetry()
    {
        _retrySource = RecordAttempt(DateTimeOffset.UtcNow, isFinal: false);
        _waiting = true;
        Update(Volatile.Read(ref _view) with { Phase = "retryWaiting" });
    }

    internal void BeginRetry(DebugExecutionOperations.Attempt next, DateTimeOffset now)
    {
        _earlier.Add(_retrySource!);
        _retrySource = null;
        Identity = next; _attemptStarted = now; _waiting = false;
        _logs.Clear(); _images.Clear();
        Update(NewView());
    }

    internal async Task ExecuteAttemptAsync(TimeSpan duration, DebugRunDisposition outcome, string digest)
    {
        _digest = digest;
        var source = _items.First(item => item.Disposition == ExecutionExplanationDisposition.Runnable).Source.Script.Target?.Kind;
        _preview = _media.Register(Subject, new(_instance.InstanceId, Identity.RunId, Identity.AttemptId),
            static () => { }, CaptureAsync, source == AutomationTargetKind.Android ? "emulator" : "pc_game");
        for (var index = 0; index < _items.Length; index++)
        {
            Stopping.ThrowIfCancellationRequested();
            var step = Volatile.Read(ref _view).Steps[index];
            if (step.Phase == "skipped") continue;
            if (step.DependsOn.Any(id => Volatile.Read(ref _view).Steps.All(prior => prior.StepId != id || prior.Business != nameof(BusinessOutcome.Succeeded))))
            {
                SetStep(index, step with { Phase = "skipped", ReasonCode = "execution_queue_dependency_not_successful" });
                continue;
            }
            await ExecuteStepAsync(index, step, duration / 3, outcome).ConfigureAwait(false);
            if (outcome is DebugRunDisposition.Retry or DebugRunDisposition.Cancel) return;
        }
    }

    private async Task ExecuteStepAsync(int index, ExecutionStepView step, TimeSpan interval, DebugRunDisposition outcome)
    {
        var started = DateTimeOffset.UtcNow;
        var source = _items[index].Source;
        var stepLogs = await OpenLogsAsync(step).ConfigureAwait(false);
        step = step with { Phase = "running", InvocationOrdinal = 1, Engine = nameof(EngineOutcome.Running),
            Tasks = Tasks(source, null, running: true) };
        SetStep(index, step);
        try
        {
            stepLogs.Write(RunLogRole.PreHook, "Simulated pre-run hook started.");
            stepLogs.Write(RunLogRole.Main, $"{source.Script.Name} · {source.User.Name}");
            await Task.Delay(interval, Stopping).ConfigureAwait(false);
            stepLogs.Write(RunLogRole.PreHook, "Simulated pre-run hook completed.");
            stepLogs.Write(RunLogRole.Main, "Simulated task is running.");
            await Task.Delay(interval, Stopping).ConfigureAwait(false);
            step = step with { Phase = "collecting" };
            SetStep(index, step);
            stepLogs.Write(RunLogRole.PostHook, "Simulated post-run hook started.");
            await Task.Delay(interval, Stopping).ConfigureAwait(false);
            if (outcome == DebugRunDisposition.Cancel) _stopping.Cancel();
            Stopping.ThrowIfCancellationRequested();
            FinishStep(index, step, started, outcome, stepLogs);
        }
        catch (OperationCanceledException) when (Stopping.IsCancellationRequested)
        {
            FinishStep(index, step, started, DebugRunDisposition.Cancel, stepLogs);
            throw;
        }
        finally
        {
            var finished = await stepLogs.CloseAsync().ConfigureAwait(false);
            foreach (var log in finished) _logs.Add(log with { Position = _logs.Count });
        }
    }

    private void FinishStep(int index, ExecutionStepView step, DateTimeOffset started, DebugRunDisposition outcome, StepLogs logs)
    {
        var (engine, business, reason, result) = outcome switch
        {
            DebugRunDisposition.Succeed => (EngineOutcome.Succeeded, BusinessOutcome.Succeeded, "execution_business_succeeded", DebugRunResult.Succeeded),
            DebugRunDisposition.Retry => (EngineOutcome.Failed, BusinessOutcome.Failed, "execution_step_stall_timeout", DebugRunResult.TimedOut),
            DebugRunDisposition.Fail => (EngineOutcome.Failed, BusinessOutcome.Failed, "execution_business_failed", DebugRunResult.Failed),
            _ => (EngineOutcome.Cancelled, BusinessOutcome.Cancelled, Cancelled, DebugRunResult.Failed)
        };
        var ended = DateTimeOffset.UtcNow;
        logs.Write(RunLogRole.Main, reason, outcome != DebugRunDisposition.Succeed);
        logs.Write(RunLogRole.PostHook, "Simulated post-run hook closed.");
        var source = _items[index].Source;
        _images.Add(ArchiveImage(step, index, ended));
        if (outcome == DebugRunDisposition.Succeed && Selection.Request.Target is not ProjectInitializationTarget)
            _successes.TryAdd(source.Binding.Id, started.UtcTicks);
        SetStep(index, step with
        {
            Phase = "restored", Engine = engine.ToString(), Business = business.ToString(), ReasonCode = reason,
            Invocations = [new(1, engine.ToString(), business.ToString(), reason)
                { StartedAt = started, EndedAt = ended, DurationMilliseconds = (long)(ended - started).TotalMilliseconds }],
            Tasks = Tasks(source, result, running: false)
        });
    }

    private ExecutionRunView NewView() => new(Identity.OperationId, Identity.RunId, Identity.AttemptId, Identity.Ordinal,
        "running", false, _items.Select(item => CreateStep(item)).ToArray()) { Display = _display };

    private ExecutionStepView CreateStep(ExecutionItemExplanation item)
    {
        var source = item.Source;
        var required = Selection.Queue?.SuccessDependencies.FirstOrDefault(value => value.ScriptId == source.Script.Id)?.RequiredScriptIds ?? [];
        var dependsOn = _items.Take(source.Ordinal).Where(prior => required.Contains(prior.Source.Script.Id))
            .Select(prior => StepId(prior.Source.Ordinal)).ToArray();
        var roles = new List<string> { "main" };
        if (source.Binding.PreHook is not null) roles.Add("preHook");
        if (source.Binding.PostHook is not null) roles.Add("postHook");
        var runnable = item.Disposition == ExecutionExplanationDisposition.Runnable;
        return new(StepId(source.Ordinal), source.Script.Id.ToString("D"), source.User.Id.ToString("D"),
            source.Binding.Id.ToString("D"), dependsOn, runnable ? "pending" : "skipped", Tasks(source, null, running: false))
        {
            HasTaskReport = source.Script.Kind != AutomationKind.Generic, LogRoles = roles.ToArray(),
            ReasonCode = runnable ? "execution_not_started" : item.ReasonCode
        };
    }

    private IReadOnlyList<ExecutionTaskView> Tasks(ExecutionSelectionItem source, DebugRunResult? result, bool running) =>
        source.Script.Kind == AutomationKind.Generic ? [] : DebugGameProfiles.Tasks(source.Script.Order, result, running,
            source.Script.ExtensionId, _adapters.GetValueOrDefault(source.Binding.Id)?.ExtraTask == true);

    private static string StepId(int ordinal) => FormattableString.Invariant($"step-{ordinal + 1}");

    private void SetStep(int index, ExecutionStepView step)
    {
        var view = Volatile.Read(ref _view);
        var steps = view.Steps.ToArray(); steps[index] = step;
        Update(view with { Steps = steps, Phase = step.Phase == "collecting" ? "collecting" : "running" });
    }

    private void Update(ExecutionRunView view) { Volatile.Write(ref _view, view); _changed(); }

    private ExecutionRunView WithAuthority(ExecutionRunView view, string? subject) => view with
    {
        CanCancel = Subject == subject && CanCancel,
        CancellationRequested = Stopping.IsCancellationRequested,
        Phase = Stopping.IsCancellationRequested && !_sealed ? "stopping" : view.Phase
    };

    internal async ValueTask ClosePreviewAsync()
    {
        if (_preview is not { } preview) return;
        await preview.DisposeAsync().ConfigureAwait(false);
        _preview = null;
    }

    public void Dispose() => _stopping.Dispose();
}
