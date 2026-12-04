namespace NexusPipeline.Platform.Storage.Execution;

internal sealed class RunLogReadStream(FileStream file, IReadOnlyList<RunLogSliceFile> slices, IDisposable lease) : Stream
{
    private readonly long _length = slices.Sum(slice => slice.SizeBytes);
    private long _position, _readInSlice;
    private int _index;
    private bool _disposed;

    public override bool CanRead => !_disposed;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length { get { ObjectDisposedException.ThrowIf(_disposed, this); return _length; } }
    public override long Position { get => _position; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var count = Prepare(buffer.Length);
        if (count == 0) return 0;
        var read = file.Read(buffer[..count]);
        Advance(read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var count = Prepare(buffer.Length);
        if (count == 0) return 0;
        var read = await file.ReadAsync(buffer[..count], cancellationToken).ConfigureAwait(false);
        Advance(read);
        return read;
    }

    private int Prepare(int count)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (count == 0 || _index == slices.Count) return 0;
        var slice = slices[_index];
        file.Position = slice.Offset + _readInSlice;
        return (int)Math.Min(count, slice.SizeBytes - _readInSlice);
    }

    private void Advance(int count)
    {
        if (count == 0) throw RunLogFile.Invalid();
        _position += count;
        _readInSlice += count;
        if (_readInSlice != slices[_index].SizeBytes) return;
        _readInSlice = 0;
        _index++;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            try { file.Dispose(); }
            finally { lease.Dispose(); }
        }
        base.Dispose(disposing);
    }

    public override void Flush() => ObjectDisposedException.ThrowIf(_disposed, this);
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
