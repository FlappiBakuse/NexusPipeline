using Acornima.Ast;
using Jint;
using System.ComponentModel;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Processes;
using System.Security.Cryptography;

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

internal sealed record JudgementFailure(string Stage, string Effect, string Type, int HResult, long? StderrBytes);

internal sealed class JudgementDiagnostics
{
    private const int Maximum = 8;
    private static readonly string[] Stages = ["read", "prepare-write", "create", "open-write", "truncate", "write", "flush", "file-release",
        "python-start", "python-send", "python-reply", "python-exit", "python-stop", "python-decode", "python-script", "python-release", "python-drain"];
    private static readonly string[] Effects = ["read-only", "not-started", "partial-or-unknown", "completed", "failed", "cleanup"];
    private static readonly string[] Types = ["IOException", "FileNotFoundException", "DirectoryNotFoundException", "EndOfStreamException",
        "UnauthorizedAccessException", "ArgumentException", "JsonException", "InvalidOperationException", "Win32Exception",
        "ObjectDisposedException", "OperationCanceledException", "TaskCanceledException", "TimeoutException", "Exception",
        "SyntaxError", "ValueError", "TypeError", "KeyError", "NameError", "RuntimeError", "OSError", "AssertionError"];
    private readonly List<JudgementFailure> _failures = [];
    internal IReadOnlyList<JudgementFailure>? Failures => _failures.Count == 0 ? null : _failures;

    internal void Add(string stage, string effect, Exception error, long? stderrBytes)
    {
        var type = error.GetType().Name;
        Add(new(stage, effect, Types.Contains(type) ? type : "Exception", error.HResult, stderrBytes));
    }

    internal void AddPythonFault(string type, long stderrBytes) => Add(new("python-script", "failed", type, 0, stderrBytes));

    private void Add(JudgementFailure value)
    {
        if (_failures.Count < Maximum && !_failures.Contains(value)) _failures.Add(value);
    }

    internal static bool IsPythonType(string? type) => type is "SyntaxError" or "ValueError" or "TypeError" or "KeyError" or
        "NameError" or "RuntimeError" or "OSError" or "AssertionError" or "Exception";

    internal static void Require(IReadOnlyList<JudgementFailure>? failures)
    {
        if (failures is null) return;
        if (failures.Count is 0 or > Maximum || failures.Any(failure => failure is null ||
            !Stages.Contains(failure.Stage) || !Effects.Contains(failure.Effect) || !Types.Contains(failure.Type) ||
            failure.StderrBytes is < 0 or > 20 * 1024 * 1024 + 4096 ||
            failure.StderrBytes is not null && !failure.Stage.StartsWith("python-", StringComparison.Ordinal)))
            throw new JsonException("judgement_diagnostics_invalid");
    }
}

[SupportedOSPlatform("windows")]
internal sealed class JudgementProbeBridge(JudgementWorkerInvocation invocation,
    Func<JudgementProbeRequest, CancellationToken, Task<JudgementProbeReply>> exchange,
    CancellationToken cancellation) : IDisposable
{
    private readonly IncrementalHash _transcript = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    private long _encodedBytes;
    internal int ProbeCount { get; private set; }

    internal JsonElement Call(string method, JsonElement options)
    {
        var request = new JudgementProbeRequest(JudgementProbeProtocol.RequestFormat, 1, invocation.Identity,
            invocation.Generation, invocation.InputSha256, ProbeCount + 1, method, options.Clone());
        var reply = ForwardAsync(request).GetAwaiter().GetResult();
        if (reply.FaultCode is { } fault) throw new IOException(fault);
        return reply.Result!.Value.Clone();
    }

    internal async Task<JudgementProbeReply> ForwardAsync(JudgementProbeRequest request)
    {
        cancellation.ThrowIfCancellationRequested();
        JudgementProbeProtocol.Require(request, invocation, ProbeCount + 1);
        var reply = await exchange(request, cancellation).ConfigureAwait(false);
        JudgementProbeProtocol.Require(reply, request);
        using var frame = new JudgementProbeFrame(new(request, reply));
        // The received exchange remains in the transcript if the cumulative allowance faults the call.
        _transcript.AppendData(frame.Bytes.Span);
        _encodedBytes = checked(_encodedBytes + frame.Bytes.Length);
        ProbeCount++;
        if (_encodedBytes > invocation.ProbeEvidenceAllowance) throw new IOException("judgement_probe_protocol_unrecognized");
        cancellation.ThrowIfCancellationRequested();
        return reply;
    }

    internal string FinishTranscript() => Convert.ToHexStringLower(_transcript.GetHashAndReset());

    public void Dispose() => _transcript.Dispose();
}
