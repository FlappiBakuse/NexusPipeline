using System.Buffers.Binary;
using System.Security.Cryptography;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Media;

internal sealed class CapturePngSpool : IDisposable
{
    private readonly Stream _stream;
    private readonly StableDirectoryLease? _directory;
    private readonly int? _width, _height;
    private readonly Guid _requestId;
    private bool _complete, _readStarted;
    private CapturePngInfo? _verified;
    internal const long MaximumBytes = 8388608;

    internal CapturePngSpool(RuntimeInstance instance, Guid requestId) : this(requestId, null, null, instance) { }

    internal CapturePngSpool(RuntimeInstance instance, Guid requestId, int width, int height) : this(requestId, width, height, instance) { }

    internal CapturePngSpool(Guid requestId, int? width, int? height) : this(requestId, width, height, null) { }

    private CapturePngSpool(Guid requestId, int? width, int? height, RuntimeInstance? instance)
    {
        if (requestId == Guid.Empty || width.HasValue != height.HasValue || width is < 1 or > 8192 || height is < 1 or > 8192 ||
            (long?)width * height > 33554432) throw new ArgumentException("capture_spool_bounds_invalid");
        _requestId = requestId; _width = width; _height = height;
        if (instance is null) { _stream = new MemoryStream(); return; }
        var directory = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(new RuntimeLayout(instance).Temp, "captures"));
        Directory.CreateDirectory(directory); _directory = StableDirectoryLease.Acquire(directory);
        try
        {
            // DeleteOnClose also removes the private spool when a crashed owner loses its kernel handles.
            _stream = new FileStream(Path.Combine(directory, ".capture-" + requestId.ToString("N") + ".tmp"), FileMode.CreateNew,
                FileAccess.ReadWrite, FileShare.None, 16384, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        }
        catch { _directory.Dispose(); throw; }
    }

    internal async Task ReadOutputAsync(Stream output, CancellationToken cancellation)
    {
        if (_readStarted) throw new IOException("capture_spool_already_written");
        _readStarted = true;
        if (_width is not null)
        {
            var prefix = new byte[32]; await output.ReadExactlyAsync(prefix, cancellation).ConfigureAwait(false);
            if (!prefix.AsSpan(0, 8).SequenceEqual("NXSCAP01"u8) || new Guid(prefix.AsSpan(8, 16)) != _requestId ||
                BinaryPrimitives.ReadInt32LittleEndian(prefix.AsSpan(24)) != _width ||
                BinaryPrimitives.ReadInt32LittleEndian(prefix.AsSpan(28)) != _height) throw new IOException("capture_worker_frame_unbound");
        }
        var buffer = new byte[16384];
        while (true)
        {
            var count = await output.ReadAsync(buffer, cancellation).ConfigureAwait(false);
            if (count == 0) break;
            await WriteAsync(buffer.AsMemory(0, count), cancellation).ConfigureAwait(false);
        }
        await _stream.FlushAsync(cancellation).ConfigureAwait(false); _complete = true;
    }

    internal async Task ReadLengthAsync(Stream output, int length, CancellationToken cancellation)
    {
        if (_readStarted || length < 57 || length > MaximumBytes) throw new IOException("capture_frame_length_invalid");
        _readStarted = true;
        if (_stream is MemoryStream memory) memory.Capacity = length;
        var buffer = new byte[16384]; var remaining = length;
        while (remaining > 0)
        {
            var count = await output.ReadAsync(buffer.AsMemory(0, Math.Min(buffer.Length, remaining)), cancellation).ConfigureAwait(false);
            if (count == 0) throw new EndOfStreamException("capture_frame_incomplete");
            await _stream.WriteAsync(buffer.AsMemory(0, count), cancellation).ConfigureAwait(false);
            remaining -= count;
        }
        await _stream.FlushAsync(cancellation).ConfigureAwait(false);
        _complete = true;
    }

    private ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellation)
    {
        var length = _stream.Length + bytes.Length;
        if (length > MaximumBytes) throw new IOException("capture_worker_frame_byte_limit");
        if (_stream is MemoryStream memory && length > memory.Capacity)
            memory.Capacity = (int)Math.Min(MaximumBytes, Math.Max(length, 2L * memory.Capacity));
        return _stream.WriteAsync(bytes, cancellation);
    }

    internal (long Size, string Sha256, CapturePngInfo Image) WritePng(string path)
    {
        if (_directory is null) throw new IOException("capture_preview_persistence_invalid");
        var image = VerifyFrame();
        _stream.Position = 0;
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 65536);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            int count;
            while ((count = _stream.Read(buffer, 0, 65536)) != 0)
            {
                output.Write(buffer.AsSpan(0, count));
                hash.AppendData(buffer.AsSpan(0, count));
            }
            return (_stream.Length, Convert.ToHexStringLower(hash.GetHashAndReset()), image);
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer); }
    }

    internal CapturePngInfo VerifyFrame()
    {
        if (!_complete) throw new IOException("capture_worker_output_incomplete");
        if (_verified is { } verified) return verified;
        _stream.Position = 0;
        var info = _width is { } width
            ? RgbCapturePng.Verify(_stream, width, _height!.Value)
            : BoundedCapturePng.Verify(_stream, allowRgba: true, allowAncillary: true);
        _stream.Position = 0;
        _verified = info;
        return info;
    }

    internal NexusPipeline.Core.Media.PreviewImage ReadLiveFrame()
    {
        var image = VerifyFrame();
        if (_stream is MemoryStream memory)
            return new(image.Width, image.Height, memory.GetBuffer().AsSpan(0, checked((int)memory.Length)), default);
        _stream.Position = 0;
        var bytes = new byte[checked((int)_stream.Length)];
        _stream.ReadExactly(bytes);
        return new(image.Width, image.Height, bytes, default);
    }

    internal CapturePngInfo ReadVerifiedInfo()
    {
        if (_width is not null) throw new IOException("capture_worker_output_incomplete");
        return VerifyFrame();
    }

    public void Dispose() { _verified = null; _stream.Dispose(); _directory?.Dispose(); }
}
