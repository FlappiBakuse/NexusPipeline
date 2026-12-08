using System.Buffers.Binary;

namespace NexusPipeline.Platform.Processes;

internal static class ProcessFrames
{
    internal static async Task<byte[]?> ReadAsync(Stream input, CancellationToken cancellation, int maximumBytes)
    {
        var prefix = new byte[4];
        if (await input.ReadAsync(prefix.AsMemory(0, 1), cancellation).ConfigureAwait(false) == 0) return null;
        try
        {
            await input.ReadExactlyAsync(prefix.AsMemory(1), cancellation).ConfigureAwait(false);
            var size = BinaryPrimitives.ReadInt32LittleEndian(prefix);
            RequireSize(size, maximumBytes);
            var payload = new byte[size];
            await input.ReadExactlyAsync(payload, cancellation).ConfigureAwait(false);
            return payload;
        }
        catch (EndOfStreamException error) { throw new IOException("process_frame_incomplete", error); }
    }

    internal static async Task WriteAsync(Stream output, ReadOnlyMemory<byte> bytes, CancellationToken cancellation, int maximumBytes)
    {
        RequireSize(bytes.Length, maximumBytes);
        var prefix = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(prefix, bytes.Length);
        await output.WriteAsync(prefix, cancellation).ConfigureAwait(false);
        await output.WriteAsync(bytes, cancellation).ConfigureAwait(false);
        await output.FlushAsync(cancellation).ConfigureAwait(false);
    }

    private static void RequireSize(int size, int maximumBytes)
    {
        if (size < 1 || size > maximumBytes) throw new IOException("process_frame_size_invalid");
    }
}
