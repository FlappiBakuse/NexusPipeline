using System.Diagnostics;
using System.Runtime.Versioning;
using NexusPipeline.Core.Execution;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Execution.Judgement;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
internal sealed class StepJudgementWorker(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
    ExecutionPlan total, StepEvidenceBinding primary, AttemptBusinessJudgement owner, Func<bool> stopRequested,
    Func<JudgementProbeRequest, CancellationToken, Task<JudgementProbeReply>> observeProbe) : IDisposable
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _stopping = new();
    private readonly JudgementWorkerInitialization _settings = new ExecutionJudgementInputs(instance, contracts)
        .ReadInitialization(total, primary.StepId, primary, owner.InputIdentity.OwnerId);
    private Task _pending = Task.CompletedTask;
    private JudgementRunner? _runner;
    private Func<(string Text, bool Truncated)>? _readLog;
    private Action<BusinessJudgementDecision>? _accept;
    private bool _started, _closing;
    private long _lastBytes, _lastInvocation, _generation;
    private string? _fault;

    internal Task WhenIdle { get { lock (_gate) return _pending; } }

    internal TimeSpan NextCheckDelay(long observedBytes)
    {
        lock (_gate)
        {
            if (!_started || _closing || owner.IsCancelled || observedBytes == 0 || !_pending.IsCompleted ||
                _generation >= _settings.MaximumInvocations - 1 || owner.Decision is not null) return TimeSpan.MaxValue;
            return observedBytes != _lastBytes ? TimeSpan.Zero : TimeSpan.FromSeconds(30) - Stopwatch.GetElapsedTime(_lastInvocation);
        }
    }

    internal void Bind(Func<(string Text, bool Truncated)> readLog, Action<BusinessJudgementDecision> accept)
    {
        _readLog = readLog;
        _accept = accept;
    }

    internal void Start()
    {
        if (_started || _readLog is null) throw new IOException("execution_judgement_start_unavailable");
        _runner = new(_settings, observeProbe);
        _started = true;
    }

    internal bool Poll(long observedBytes)
    {
        lock (_gate)
        {
            if (!_started || _closing || owner.IsCancelled || observedBytes == 0 || !_pending.IsCompleted ||
                _generation >= _settings.MaximumInvocations - 1 || owner.Decision is not null || stopRequested()) return false;
            if (observedBytes == _lastBytes && Stopwatch.GetElapsedTime(_lastInvocation) < TimeSpan.FromSeconds(30)) return false;
            _lastBytes = observedBytes;
            _lastInvocation = Stopwatch.GetTimestamp();
            _pending = Task.Run(() => InvokeAsync(final: false));
            return true;
        }
    }

    private async Task InvokeAsync(bool final)
    {
        JudgementInvocation? accepted = null;
        try
        {
            if (stopRequested()) { owner.Cancel(); return; }
            var draft = new JudgementInputBuilder(instance, database, contracts).Prepare(total, _settings.Identity, _readLog!());
            lock (_gate)
            {
                if (!final && _closing || owner.IsCancelled || _stopping.IsCancellationRequested) return;
                accepted = final ? owner.TryBeginFinal() : owner.TryBeginPeriodic();
                if (accepted is not null) _generation = accepted.Generation;
            }
            if (accepted is null) return;
            var invocation = draft.Bind(accepted) with { ProbeEvidenceAllowance = JudgementProbeProtocol.MaximumEvidenceBytes };
            var exchange = await _runner!.InvokeAsync(invocation, _stopping.Token).ConfigureAwait(false);
            _fault = exchange.Response.FaultCode;
            if (stopRequested() || _stopping.IsCancellationRequested) owner.Cancel();
            if (exchange.Response.Result is { } result)
            {
                if (owner.Complete(accepted, result) && owner.Decision is { } decision) _accept!(decision);
            }
            else owner.CompleteFault(accepted);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException or
            System.Text.Json.JsonException or InvalidOperationException)
        {
            if (stopRequested() || _stopping.IsCancellationRequested) owner.Cancel();
            if (accepted is not null) owner.CompleteFault(accepted);
            _fault = "execution_judgement_unavailable";
        }
    }

    internal async Task FinalizeAsync()
    {
        lock (_gate) _closing = true;
        if (!_started) return;
        await WaitOrCancelAsync(WhenIdle).ConfigureAwait(false);
        if (owner.Decision is not null || owner.IsCancelled) return;
        owner.RequestFinal();
        lock (_gate) _pending = Task.Run(() => InvokeAsync(final: true));
        await WaitOrCancelAsync(WhenIdle).ConfigureAwait(false);
    }

    private async Task WaitOrCancelAsync(Task invocation)
    {
        while (!invocation.IsCompleted)
        {
            var changed = database.OperationsChanged.Observe();
            if (stopRequested())
            {
                owner.Cancel();
                await _stopping.CancelAsync().ConfigureAwait(false);
                return;
            }
            await Task.WhenAny(invocation, changed).ConfigureAwait(false);
        }
        await invocation.ConfigureAwait(false);
    }

    internal async Task StopAsync(TimeSpan timeout)
    {
        lock (_gate) _closing = true;
        await _stopping.CancelAsync().ConfigureAwait(false);
        await WhenIdle.WaitAsync(timeout).ConfigureAwait(false);
    }

    internal void Publish()
    {
        if (!_started || !WhenIdle.IsCompleted) return;
        RunJudgementStore.Write(instance, new(primary, _generation, owner.Decision, _fault));
    }

    public void Dispose()
    {
        if (!WhenIdle.IsCompleted) throw new IOException("execution_judgement_collection_pending");
        _stopping.Dispose();
    }
}
