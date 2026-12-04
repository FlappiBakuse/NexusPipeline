using Acornima.Ast;
using Jint;
using System.ComponentModel;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Processes;

namespace NexusPipeline.Platform.Execution.Judgement;

internal sealed record JudgementWorkerExchange(JudgementWorkerInvocation Invocation, JudgementWorkerResponse Response,
    IReadOnlyList<KernelProcessIdentity> InterpreterChildren)
{
    internal IReadOnlyList<JudgementProbeExchange> Probes { get; init; } = [];
}

[SupportedOSPlatform("windows")]
internal sealed class JudgementRunner(JudgementWorkerInitialization settings,
    Func<JudgementProbeRequest, CancellationToken, Task<JudgementProbeReply>> observe)
{
    private readonly Lazy<Prepared<Script>>? _prepared = settings.Language == "javascript"
        ? new(() => Engine.PrepareScript(settings.Script, strict: true)) : null;
    private int _running;
    private long _generation;
    private bool _final;

    internal async Task<JudgementWorkerExchange> InvokeAsync(JudgementWorkerInvocation invocation, CancellationToken cancellation)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            throw new IOException("judgement_worker_invocation_unavailable");
        try
        {
            if (_final || _generation >= settings.MaximumInvocations) throw new IOException("judgement_worker_invocation_unavailable");
            JudgementWorkerProtocol.Require(invocation, settings.Identity, _generation + 1);
            _generation = invocation.Generation;
            _final = invocation.IsFinal;
            return await ExecuteAsync(invocation, cancellation).ConfigureAwait(false);
        }
        finally { Volatile.Write(ref _running, 0); }
    }

    private async Task<JudgementWorkerExchange> ExecuteAsync(JudgementWorkerInvocation invocation, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(settings.InvocationTimeoutSeconds));
        var token = deadline.Token;
        var console = new JudgementConsole();
        var diagnostics = new JudgementDiagnostics();
        var exchanges = new List<JudgementProbeExchange>();
        var children = new List<KernelProcessIdentity>(1);
        long probeBytes = 0;
        using var probes = new JudgementProbeBridge(invocation, ObserveAsync, token);
        BusinessJudgementResult? result = null;
        string? fault = null;
        try
        {
            result = _prepared is { } prepared
                ? await Task.Run(() => BoundedJudgementScript.Execute(settings, invocation, console, diagnostics, probes, prepared, token), token)
                    .ConfigureAwait(false)
                : await JudgementPythonInvocation.ExecuteAsync(settings, invocation, console, diagnostics, probes, Admit, token)
                    .ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested && !cancellation.IsCancellationRequested)
        { fault = "judgement_worker_timeout"; }
        catch (TimeoutException) { fault = "judgement_worker_timeout"; }
        catch (Exception error) when (error is IOException or JsonException or ArgumentException or InvalidOperationException or Win32Exception ||
            _prepared is not null && error is not (OperationCanceledException or OutOfMemoryException or StackOverflowException or AccessViolationException))
        { fault = "judgement_worker_execution_failed"; }
        cancellation.ThrowIfCancellationRequested();
        var response = new JudgementWorkerResponse(JudgementWorkerProtocol.ResponseFormat, 1, invocation.Identity, invocation.Generation,
            invocation.IsFinal, invocation.InputSha256, fault is null ? result : null, fault)
        {
            Console = console.Entries, Diagnostics = diagnostics.Failures,
            ProbeCount = probes.ProbeCount, ProbeTranscriptSha256 = probes.FinishTranscript()
        };
        return new(invocation, response, children) { Probes = exchanges };

        void Admit(OwnedWorkerIdentity process)
        {
            token.ThrowIfCancellationRequested();
            children.Add(new(process.ProcessId, process.CreatedAtUtc, process.ImagePath));
        }

        async Task<JudgementProbeReply> ObserveAsync(JudgementProbeRequest request, CancellationToken invocationCancellation)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(invocationCancellation);
            limit.CancelAfter(request.Method == "httpGet" ? Networking.HttpGetProbe.MaximumTimeoutMilliseconds + 250 : 2000);
            var probeCancellation = limit.Token;
            var observation = Task.Run(() => observe(request, probeCancellation), probeCancellation);
            JudgementProbeReply reply;
            try
            {
                reply = await observation.WaitAsync(probeCancellation).ConfigureAwait(false);
                probeCancellation.ThrowIfCancellationRequested();
            }
            catch (OperationCanceledException) when (probeCancellation.IsCancellationRequested)
            {
                _ = observation.ContinueWith(static abandoned => _ = abandoned.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                invocationCancellation.ThrowIfCancellationRequested();
                reply = JudgementProbeProtocol.Fault(request, "judgement_probe_unavailable");
            }
            JudgementProbeProtocol.Require(reply, request);
            var reserve = (JudgementProbeProtocol.MaximumCalls - request.Ordinal) * JudgementProbeProtocol.FaultExchangeBytes;
            using var observed = new JudgementProbeFrame(new(request, reply));
            var size = observed.Bytes.Length;
            if (size > invocation.ProbeEvidenceAllowance - reserve - probeBytes)
            {
                reply = JudgementProbeProtocol.Fault(request, "judgement_probe_budget_exceeded");
                using var rejected = new JudgementProbeFrame(new(request, reply));
                size = rejected.Bytes.Length;
            }
            if (size > invocation.ProbeEvidenceAllowance - probeBytes) throw new IOException("judgement_probe_budget_exceeded");
            probeBytes += size;
            exchanges.Add(new(request, reply));
            return reply;
        }
    }
}
