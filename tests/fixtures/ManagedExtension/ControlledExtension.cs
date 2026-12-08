using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Extensibility.Lifecycle;
using NexusPipeline.Extensibility.Media;
using NexusPipeline.Extensibility.Protocol;

namespace Controlled;

public sealed class ManagedExtension(ExtensionActivationContext context) : IExtension
{
    public async ValueTask ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken)
    {
        await using var assets = await context.PackageAssets.AcquireAsync(cancellationToken);
        using var inputStream = assets.OpenRead("activation-input.json");
        var input = await JsonSerializer.DeserializeAsync<Input>(inputStream, cancellationToken: cancellationToken)
            ?? throw new IOException("fixture_input_missing");
        if (!Path.IsPathFullyQualified(input.Directory) || input.Nonce.Length != 32) throw new IOException("fixture_input_invalid");
        var directory = Path.GetFullPath(input.Directory);
        if (input.Mode == "repeat") directory = Directory.CreateDirectory(Path.Combine(directory, Guid.NewGuid().ToString("N"))).FullName;
        var resource = new Resource(directory, input.Nonce);
        await scope.OwnAsync(resource).ConfigureAwait(false);
        WriteNew(Path.Combine(directory, "activated.json"), JsonSerializer.SerializeToUtf8Bytes(new
        {
            input.Nonce, SdkAssembly = typeof(IExtension).Assembly.FullName,
            SdkLocation = typeof(IExtension).Assembly.Location
        }));
        if (input.Mode == "media-frame")
            await context.MediaPreviews.RegisterAsync("frame", new FixedProvider(), cancellationToken);
        if (input.Mode == "throw") throw new InvalidOperationException("controlled_activation_failure");
    }

    private static void WriteNew(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        stream.Write(bytes); stream.Flush(flushToDisk: true);
    }

    private sealed class FixedProvider : IMediaFrameProvider
    {
        public ValueTask<MediaFrameContent> CaptureAsync(MediaCapture request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var bytes = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/4t8AAAAASUVORK5CYII=");
            return ValueTask.FromResult(new MediaFrameContent(new MediaFrame
            {
                CapturedAt = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                Format = "nexus.media.frame", Version = 1, Capture = request, MimeType = "image/png", Width = 1, Height = 1,
                SizeBytes = bytes.Length, Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes))
            }, new MemoryStream(bytes, writable: false)));
        }
    }

    private sealed record Input(string Directory, string Nonce, string Mode);

    private sealed class Resource : IAsyncDisposable
    {
        private readonly FileStream _handle;
        private readonly string _directory, _nonce;
        private int _disposed;
        internal Resource(string directory, string nonce)
        {
            _directory = directory; _nonce = nonce;
            _handle = new(Path.Combine(directory, "resource.bin"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
            _handle.Write(Encoding.UTF8.GetBytes(nonce)); _handle.Flush(flushToDisk: true);
        }
        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                _handle.Dispose();
                WriteNew(Path.Combine(_directory, "cleaned.json"), JsonSerializer.SerializeToUtf8Bytes(new { Nonce = _nonce }));
            }
            return ValueTask.CompletedTask;
        }
    }
}
