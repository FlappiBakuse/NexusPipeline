using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Execution;

namespace NexusPipeline.Platform.Media;

[SupportedOSPlatform("windows")]
internal sealed class MuMuCaptureClient : IDisposable
{
    private readonly OwnedWorkerJob _helper;
    private readonly MuMuCaptureRequest _request;
    private readonly CapturePngSpool _png;
    private readonly List<CaptureChildLease> _children = [];
    private bool _started, _disposed;

    internal MuMuCaptureClient(OwnedWorkerJob helper, MuMuCaptureRequest request, CapturePngSpool png)
    { _helper = helper; _request = request; _png = png; }

    internal async Task<MuMuCaptureCompleted> RunAsync(Stream input, Stream output,
        Func<CaptureChildLease, Func<CancellationToken, Task>, CancellationToken, Task> admit,
        CancellationToken cancellation)
    {
        if (_started || _disposed) throw MuMuCaptureProtocol.Invalid();
        _started = true; MuMuCaptureProtocol.Require(_request);
        await MuMuCaptureProtocol.WriteAsync(output, _request, cancellation).ConfigureAwait(false);
        var count = 0; var expectedReason = "execution_capture_frame_verified";
        for (var sequence = 1; sequence <= MuMuCaptureSequence.MaximumCommands; sequence++)
        {
            var ready = await MuMuCaptureProtocol.ReadAsync<MuMuChildReady>(input, cancellation).ConfigureAwait(false);
            MuMuCaptureProtocol.Require(ready, _request, sequence);
            if (_children.Any(child => child.JobName == ready.JobName || child.ProcessIdentity == ready.Process))
                throw MuMuCaptureProtocol.Invalid();
            var child = new CaptureChildLease(_helper, _request.Binding, sequence, ready.JobName, ready.Process);
            _children.Add(child);
            await admit(child, token => MuMuCaptureProtocol.WriteAsync(output,
                new MuMuChildAdmission(MuMuCaptureProtocol.AdmissionFormat, 1, _request.Binding, sequence, ready.Process), token),
                cancellation).ConfigureAwait(false);
            var reply = await MuMuCaptureProtocol.ReadAsync<MuMuCommandReply>(input, cancellation).ConfigureAwait(false);
            MuMuCaptureProtocol.Require(reply, _request, sequence);
            VerifiedOutput? mapping = null;
            if (sequence == 2)
            {
                using var binary = new MuMuChunkStream(input, reply.StandardOutputBytes);
                await _png.ReadOutputAsync(binary, cancellation).ConfigureAwait(false);
                if (binary.FinishHash() != reply.StandardOutputSha256) throw MuMuCaptureProtocol.Invalid();
            }
            else
            {
                var captured = await ReadVerifiedOutputAsync(input, reply.StandardOutputBytes, MuMuCaptureSequence.MaximumInfoBytes,
                    reply.StandardOutputSha256, cancellation).ConfigureAwait(false);
                mapping = captured;
            }
            var error = await ReadVerifiedOutputAsync(input, reply.StandardErrorBytes, MuMuCaptureSequence.MaximumErrorBytes,
                reply.StandardErrorSha256, cancellation).ConfigureAwait(false);
            child.RequireObserved(reply.ExitCode, reply.Completion, reply.Stopped);
            count++;
            if (reply.Completion != "natural-root-exit-and-eof-before-stop" || reply.ExitCode != 0)
            { expectedReason = "execution_capture_helper_failed"; break; }
            if (mapping is { } verifiedMapping)
            {
                try
                {
                    var utf8 = new UTF8Encoding(false, true);
                    if (!string.IsNullOrWhiteSpace(utf8.GetString(error.Bytes))) throw MuMuCaptureProtocol.Invalid();
                    MuMuInfoParser.RequireCaptureMapping(utf8.GetString(verifiedMapping.Bytes), _request.Index, _request.Endpoint);
                }
                catch (Exception failure) when (failure is IOException or System.Text.Json.JsonException or DecoderFallbackException)
                { expectedReason = "execution_capture_mapping_unverified"; break; }
            }
        }
        var complete = await MuMuCaptureProtocol.ReadAsync<MuMuCaptureCompleted>(input, cancellation).ConfigureAwait(false);
        if (complete.Format != MuMuCaptureProtocol.CompletedFormat || complete.Version != 1 ||
            complete.Binding != _request.Binding || complete.Commands != count ||
            complete.ReasonCode != expectedReason || complete.Outcome !=
            (expectedReason == "execution_capture_frame_verified" ? "completed" : "unavailable") ||
            complete.Outcome == "completed" && count != 3) throw MuMuCaptureProtocol.Invalid();
        return complete;
    }

    private readonly record struct VerifiedOutput(byte[] Bytes, string Sha256);

    private static async Task<VerifiedOutput> ReadVerifiedOutputAsync(Stream input, long size, int maximum, string hash, CancellationToken cancellation)
    {
        using var bytes = new MemoryStream();
        await MuMuCaptureProtocol.ReadBytesAsync(input, size, maximum,
            chunk => bytes.WriteAsync(chunk, cancellation).AsTask(), cancellation).ConfigureAwait(false);
        var result = bytes.ToArray();
        var digest = Convert.ToHexStringLower(SHA256.HashData(result));
        if (digest != hash) throw MuMuCaptureProtocol.Invalid();
        return new(result, digest);
    }

    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        for (var index = _children.Count - 1; index >= 0; index--) _children[index].Dispose();
    }
}
