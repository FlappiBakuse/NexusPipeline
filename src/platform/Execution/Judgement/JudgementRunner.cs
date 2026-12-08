using Acornima.Ast;
using Jint;
using System.ComponentModel;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Serialization;
using System.Text;
using System.Text.Json.Serialization;

namespace NexusPipeline.Platform.Execution.Judgement;

internal sealed record JudgementSettings(Guid InstanceId, Guid AttemptId, string Script, string? PythonExecutable,
    string WorkingDirectory, PhysicalObjectIdentity WorkingDirectoryIdentity, int TimeoutSeconds, int MaximumInvocations);

internal sealed record JudgementResult(BusinessJudgementResult? Result, string? FaultCode);

[SupportedOSPlatform("windows")]
internal sealed class JudgementRunner(JudgementSettings settings,
    Func<JudgementProbeRequest, CancellationToken, Task<JudgementProbeReply>> observe)
{
    private readonly Lazy<Prepared<Script>>? _script = settings.PythonExecutable is null
        ? new(() => Engine.PrepareScript(settings.Script, strict: true)) : null;
    private int _running;
    private long _generation;
    private bool _final;

    internal async Task<JudgementResult> EvaluateAsync(long generation, bool final, JsonElement input, CancellationToken cancellation)
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            throw new IOException("judgement_worker_invocation_unavailable");
        try
        {
            cancellation.ThrowIfCancellationRequested();
            if (_final || generation <= _generation || generation > settings.MaximumInvocations)
                throw new IOException("judgement_worker_invocation_unavailable");
            _generation = generation;
            _final = final;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));
            var token = deadline.Token;
            var probes = new JudgementProbes(observe, token);
            try
            {
                var result = _script is { } script
                    ? await Task.Run(() => JudgementJavascript.Evaluate(settings, input, probes, script, token), token).ConfigureAwait(false)
                    : await JudgementPython.EvaluateAsync(settings, input, probes, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return new(result, null);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested && !cancellation.IsCancellationRequested)
            { return new(null, "judgement_worker_timeout"); }
            catch (Exception error) when (error is TimeoutException or Jint.Runtime.ExecutionCanceledException)
            {
                cancellation.ThrowIfCancellationRequested();
                return new(null, "judgement_worker_timeout");
            }
            catch (Exception error) when (error is IOException or JsonException or ArgumentException or InvalidOperationException or Win32Exception ||
                _script is not null && error is not (OperationCanceledException or OutOfMemoryException or StackOverflowException or AccessViolationException))
            { return new(null, "judgement_worker_execution_failed"); }
        }
        finally { Volatile.Write(ref _running, 0); }
    }
}

internal sealed record JudgementProbeRequest(string Method, JsonElement Options);
internal sealed record JudgementProbeReply(JsonElement? Result, string? FaultCode);

internal sealed class JudgementProbes(Func<JudgementProbeRequest, CancellationToken, Task<JudgementProbeReply>> observe,
    CancellationToken cancellation)
{
    internal const int MaximumRequestBytes = 16 * 1024;
    internal const int MaximumReplyBytes = 16 * 1024 * 1024;
    private int _calls;
    private int _remainingBytes = MaximumReplyBytes;

    internal async Task<JudgementProbeReply> ObserveAsync(JudgementProbeRequest request)
    {
        cancellation.ThrowIfCancellationRequested();
        if (++_calls > 16 || request.Method is not ("processes" or "windows" or "httpGet") ||
            request.Options.ValueKind != JsonValueKind.Object)
            return new(null, "judgement_probe_options_invalid");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(request.Method == "httpGet" ? Networking.HttpGetProbe.MaximumTimeoutMilliseconds + 250 : 2000);
        var probeToken = limit.Token;
        var observation = Task.Run(() => observe(request, probeToken), probeToken);
        try
        {
            var reply = await observation.WaitAsync(limit.Token).ConfigureAwait(false);
            limit.Token.ThrowIfCancellationRequested();
            return reply;
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested)
        {
            _ = observation.ContinueWith(static abandoned => _ = abandoned.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            cancellation.ThrowIfCancellationRequested();
            return new(null, "judgement_probe_unavailable");
        }
    }

    internal byte[] EncodeReply(JudgementProbeReply reply)
    {
        if (reply.Result is not null && _remainingBytes > 0)
        {
            try
            {
                var bytes = JudgementJson.Encode(reply, _remainingBytes);
                _remainingBytes -= bytes.Length;
                return bytes;
            }
            catch (JsonException) { }
        }
        return JudgementJson.Encode(reply.Result is null ? reply : new(null, "judgement_probe_budget_exceeded"), 4096);
    }

    internal JsonElement Call(string method, JsonElement options)
    {
        var reply = ObserveAsync(new(method, options.Clone())).GetAwaiter().GetResult();
        if (reply.FaultCode is { } fault) throw new IOException(fault);
        var value = reply.Result!.Value;
        _remainingBytes -= JudgementJson.Utf8.GetByteCount(value.GetRawText());
        if (_remainingBytes < 0) throw new IOException("judgement_probe_budget_exceeded");
        return value;
    }
}

internal static class JudgementJson
{
    internal const int MaximumInputBytes = 32 * 1024 * 1024;
    internal const int MaximumLogBytes = 4 * 1024 * 1024;
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new CanonicalStringEnumConverter<BusinessOutcome>(JsonNamingPolicy.CamelCase) }
    };

    internal static byte[] Encode<T>(T value, int limit) => BoundedJson.Serialize(value, Options, limit);

    internal static T Decode<T>(JsonElement value) => StrictJson.DecodeExact<T>(value, Options)
        ?? throw new JsonException("judgement_worker_protocol_unrecognized");

    internal static BusinessJudgementResult ReadResult(JsonElement value)
    {
        var result = Decode<BusinessJudgementResult>(value);
        if (result.Outcome is not (BusinessOutcome.Unverified or BusinessOutcome.Succeeded or BusinessOutcome.Partial or BusinessOutcome.Failed) ||
            result.Reason is null || result.Reason.Length > 4096 || result.Outcome != BusinessOutcome.Unverified && string.IsNullOrWhiteSpace(result.Reason))
            throw new JsonException("judgement_worker_result_invalid");
        return result;
    }
}
