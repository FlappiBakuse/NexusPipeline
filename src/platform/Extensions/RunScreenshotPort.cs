using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Media;
using NexusPipeline.Extensibility.Media;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Platform.Extensions;

public sealed class RunScreenshotPort : IRunScreenshotPort
{
    private readonly ExtensionScope _scope;
    private readonly IMediaFrameSource _source;
    private readonly IRunMediaAuthorization _authorization;
    private readonly bool _declared;

    public RunScreenshotPort(ExtensionManifest manifest, ExtensionScope scope, IMediaFrameSource source,
        IRunMediaAuthorization authorization, ContractReader reader)
    {
        var admitted = new ExtensionManifestAdmission(reader).ReadCurrent(JsonSerializer.SerializeToUtf8Bytes(manifest), scope.Activation.ExtensionId);
        _scope = scope;
        _source = source;
        _authorization = authorization;
        _declared = admitted.Capabilities.Contains("media.capture", StringComparer.Ordinal);
    }

    public async ValueTask<MediaFrameContent> CaptureAsync(MediaCapture request, CancellationToken cancellationToken)
    {
        if (!_declared) throw new UnauthorizedAccessException("media_capture_capability_required");
        EnsurePublished();
        if (request is null || request.Format != "nexus.media.capture" || request.Version != 1 ||
            !ControlRequestJson.Revision(request.Sequence, 1) ||
            !Guid.TryParseExact(request.InstanceId, "D", out var instance) || !Guid.TryParseExact(request.RunId, "D", out var run) ||
            !Guid.TryParseExact(request.AttemptId, "D", out var attempt) || !Guid.TryParseExact(request.PreviewId, "D", out var preview) ||
            !Guid.TryParseExact(request.RequestId, "D", out var captureRequest))
            throw ControlRequestJson.Invalid();
        var context = new RunMediaContext(instance, run, attempt);
        _authorization.AssertAllowed(context, _scope.Activation.ExtensionId);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _scope.Cancellation);
        cancellation.Token.ThrowIfCancellationRequested();
        var image = await _source.CaptureAsync(new(context, preview, captureRequest, request.Sequence, _scope.Activation.ExtensionId),
            cancellation.Token).ConfigureAwait(false);
        cancellation.Token.ThrowIfCancellationRequested();
        EnsurePublished();
        _authorization.AssertAllowed(context, _scope.Activation.ExtensionId);
        var bytes = image.Png.ToArray();
        var descriptor = new MediaFrame
        {
            Format = "nexus.media.frame", Version = 1, Capture = request, MimeType = "image/png",
            Width = image.Width, Height = image.Height, SizeBytes = bytes.Length,
            CapturedAt = image.CapturedAt.UtcDateTime.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes))
        };
        return new(descriptor, new MemoryStream(bytes, writable: false));
    }

    private void EnsurePublished()
    {
        _scope.Cancellation.ThrowIfCancellationRequested();
        if (!_scope.IsPublished) throw new InvalidOperationException("extension_activation_not_published");
    }
}
