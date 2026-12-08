using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Platform.Execution.Judgement;

[SupportedOSPlatform("windows")]
internal static class JudgementPython
{
    private const int MaximumResultBytes = 128 * 1024;
    private const string Bootstrap = """
import contextlib
import io
import json
import struct
import sys

def exact(stream, count):
    result = bytearray()
    while len(result) < count:
        part = stream.read(count - len(result))
        if not part:
            raise ValueError('judgement_python_input_incomplete')
        result.extend(part)
    return result

def read_frame(source, maximum):
    size = struct.unpack('<i', exact(source, 4))[0]
    if not 1 <= size <= maximum:
        raise ValueError('judgement_python_frame_size_invalid')
    return json.loads(exact(source, size).decode('utf-8', errors='strict'))

def write_frame(target, value, maximum):
    payload = json.dumps(value, ensure_ascii=False, allow_nan=False, separators=(',', ':')).encode('utf-8')
    if not 1 <= len(payload) <= maximum:
        raise ValueError('judgement_python_frame_size_invalid')
    target.write(struct.pack('<i', len(payload)))
    target.write(payload)
    target.flush()

class ProbeApi:
    def __init__(self, source, target):
        object.__setattr__(self, '_source', source)
        object.__setattr__(self, '_target', target)

    def __setattr__(self, name, value):
        raise AttributeError('judgement_probe_api_frozen')

    def processes(self, options=None):
        return self._call('processes', options)

    def windows(self, options=None):
        return self._call('windows', options)

    def httpGet(self, options=None):
        return self._call('httpGet', options)

    def _call(self, method, options):
        write_frame(self._target, {'method': method, 'options': {} if options is None else options}, 16384)
        reply = read_frame(self._source, 16777216)
        if reply['faultCode'] is not None:
            raise ValueError(reply['faultCode'])
        return reply['result']

class NexusApi:
    __slots__ = ('probes',)
    def __init__(self, probes):
        object.__setattr__(self, 'probes', probes)
    def __setattr__(self, name, value):
        raise AttributeError('judgement_api_frozen')

class LimitedText(io.TextIOBase):
    def __init__(self):
        self.size = 0
    def writable(self):
        return True
    def write(self, value):
        self.size += len(value.encode('utf-8', errors='strict'))
        if self.size > 16384:
            raise ValueError('judgement_python_text_output_exceeded')
        return len(value)

source, target = sys.stdin.buffer, sys.stdout.buffer
request = read_frame(source, 33554432)
namespace = {'__name__': '__nexus_judgement__', 'nexus': NexusApi(ProbeApi(source, target))}
console = LimitedText()
try:
    with contextlib.redirect_stdout(console), contextlib.redirect_stderr(console):
        exec(compile(request['script'], '<judgement>', 'exec'), namespace)
        result = namespace['nexus_judge'](request['input'])
except Exception:
    write_frame(target, {'faultCode': 'judgement_worker_execution_failed'}, 131072)
else:
    write_frame(target, {'result': result}, 131072)
""";

    internal static async Task<BusinessJudgementResult> EvaluateAsync(JudgementSettings settings, JsonElement input,
        JudgementProbes probes, CancellationToken cancellation)
    {
        using var job = new OwnedWorkerJob(kernelIdentityOnly: true);
        using var output = new OwnedProcessOutput(redirectInput: true);
        using var pipeCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var token = pipeCancellation.Token;
        var root = job.Start(settings.PythonExecutable!, ["-I", "-B", "-u", "-c", Bootstrap],
            settings.WorkingDirectory, settings.InstanceId, settings.AttemptId, _ => { }, output);
        var errors = DrainErrorsAsync(output.StandardError, token);
        var result = ExchangeAsync(output, settings.Script, input, probes, token);
        var stopped = false;
        try
        {
            if (await Task.WhenAny(result, errors).ConfigureAwait(false) == errors)
                await errors.ConfigureAwait(false);
            var observed = await result.ConfigureAwait(false);
            output.CompleteInput();
            var exitCode = await job.AwaitRootAsync(root, TimeSpan.FromSeconds(settings.TimeoutSeconds), token).ConfigureAwait(false);
            if (exitCode is null) throw new TimeoutException("judgement_python_timeout");
            if (exitCode != 0) throw new IOException("judgement_python_exit_failed");
            await StopFamilyAsync().ConfigureAwait(false);
            stopped = true;
            await errors.ConfigureAwait(false);
            if (await ProcessFrames.ReadAsync(output.StandardOutput, token, MaximumResultBytes).ConfigureAwait(false) is not null)
                throw new IOException("judgement_python_extra_result");
            return observed;
        }
        finally
        {
            try
            {
                if (!stopped) await StopFamilyAsync().ConfigureAwait(false);
            }
            finally
            {
                await pipeCancellation.CancelAsync().ConfigureAwait(false);
                await ObservePipeAsync(result).ConfigureAwait(false);
                await ObservePipeAsync(errors).ConfigureAwait(false);
            }
        }

        async Task StopFamilyAsync()
        {
            if (!await job.StopAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false))
                throw new IOException("judgement_python_family_not_stopped");
        }
    }

    private static async Task<BusinessJudgementResult> ExchangeAsync(OwnedProcessOutput output, string script,
        JsonElement input, JudgementProbes probes, CancellationToken cancellation)
    {
        var request = JudgementJson.Encode(new { script, input }, JudgementJson.MaximumInputBytes);
        await ProcessFrames.WriteAsync(output.StandardInput, request, cancellation, JudgementJson.MaximumInputBytes).ConfigureAwait(false);
        while (await ProcessFrames.ReadAsync(output.StandardOutput, cancellation, MaximumResultBytes).ConfigureAwait(false) is { } payload)
        {
            using var frame = StrictJson.Parse(payload);
            var value = frame.RootElement;
            if (value.ValueKind != JsonValueKind.Object) throw new JsonException("judgement_python_reply_invalid");
            if (value.TryGetProperty("method", out _))
            {
                if (payload.Length > JudgementProbes.MaximumRequestBytes)
                    throw new JsonException("judgement_probe_options_invalid");
                var probe = JudgementJson.Decode<JudgementProbeRequest>(value);
                var reply = await probes.ObserveAsync(probe).ConfigureAwait(false);
                await ProcessFrames.WriteAsync(output.StandardInput, probes.EncodeReply(reply), cancellation, JudgementProbes.MaximumReplyBytes).ConfigureAwait(false);
            }
            else
            {
                if (value.EnumerateObject().Count() != 1 || !value.TryGetProperty("result", out var result))
                    throw new IOException("judgement_worker_execution_failed");
                return JudgementJson.ReadResult(result);
            }
        }
        throw new IOException("judgement_python_result_missing");
    }

    private static async Task DrainErrorsAsync(Stream input, CancellationToken cancellation)
    {
        var buffer = new byte[4096];
        var total = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, cancellation).ConfigureAwait(false)) != 0)
        {
            total += count;
            if (total > 20 * 1024 * 1024) throw new IOException("judgement_python_error_output_exceeded");
        }
    }

    private static async Task ObservePipeAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception error) when (error is IOException or JsonException or OperationCanceledException or ObjectDisposedException) { }
    }
}
