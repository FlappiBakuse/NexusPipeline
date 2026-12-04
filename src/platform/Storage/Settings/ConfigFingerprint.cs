using System.Buffers;
using System.Buffers.Binary;
using System.Numerics;

namespace NexusPipeline.Platform.Storage.Settings;

internal readonly record struct ConfigFingerprint(long Length, DateTime LastWriteTimeUtc, ulong XxHash64)
{
    private const ulong P1 = 11400714785074694791UL;
    private const ulong P2 = 14029467366897019727UL;
    private const ulong P3 = 1609587929392839161UL;
    private const ulong P4 = 9650029242287828579UL;
    private const ulong P5 = 2870177450012600261UL;

    internal static ulong Hash(ReadOnlySpan<byte> data)
    {
        var lanes = new Lanes();
        var prefix = data.Length & ~31;
        lanes.Append(data[..prefix]);
        return Finish(prefix == 0 ? P5 : lanes.Merge(), (ulong)data.Length, data[prefix..]);
    }

    internal static ulong HashFile(FileStream source, long size, CancellationToken cancellation, Stream? copy = null)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            var lanes = new Lanes();
            var remaining = size;
            while (remaining >= 32)
            {
                cancellation.ThrowIfCancellationRequested();
                var block = buffer.AsSpan(0, (int)Math.Min(65536, remaining & ~31L));
                source.ReadExactly(block);
                copy?.Write(block);
                lanes.Append(block);
                remaining -= block.Length;
            }
            cancellation.ThrowIfCancellationRequested();
            var tail = buffer.AsSpan(0, (int)remaining);
            source.ReadExactly(tail);
            copy?.Write(tail);
            if (source.Length != size) throw new IOException("configuration_file_changed");
            return Finish(size < 32 ? P5 : lanes.Merge(), (ulong)size, tail);
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private static ulong Finish(ulong hash, ulong size, ReadOnlySpan<byte> remaining)
    {
        hash += size;
        while (remaining.Length >= 8)
        {
            hash ^= Round(0, BinaryPrimitives.ReadUInt64LittleEndian(remaining));
            hash = BitOperations.RotateLeft(hash, 27) * P1 + P4;
            remaining = remaining[8..];
        }
        if (remaining.Length >= 4)
        {
            hash ^= BinaryPrimitives.ReadUInt32LittleEndian(remaining) * P1;
            hash = BitOperations.RotateLeft(hash, 23) * P2 + P3;
            remaining = remaining[4..];
        }
        foreach (var value in remaining) hash = BitOperations.RotateLeft(hash ^ (value * P5), 11) * P1;
        hash = (hash ^ (hash >> 33)) * P2;
        hash = (hash ^ (hash >> 29)) * P3;
        return hash ^ (hash >> 32);
    }

    private static ulong Round(ulong hash, ulong lane) => BitOperations.RotateLeft(hash + lane * P2, 31) * P1;

    private struct Lanes()
    {
        private ulong _a = unchecked(P1 + P2);
        private ulong _b = P2;
        private ulong _c = 0;
        private ulong _d = unchecked(0UL - P1);

        internal void Append(ReadOnlySpan<byte> data)
        {
            for (; !data.IsEmpty; data = data[32..])
            {
                _a = Round(_a, BinaryPrimitives.ReadUInt64LittleEndian(data));
                _b = Round(_b, BinaryPrimitives.ReadUInt64LittleEndian(data[8..]));
                _c = Round(_c, BinaryPrimitives.ReadUInt64LittleEndian(data[16..]));
                _d = Round(_d, BinaryPrimitives.ReadUInt64LittleEndian(data[24..]));
            }
        }

        internal readonly ulong Merge()
        {
            var hash = BitOperations.RotateLeft(_a, 1) + BitOperations.RotateLeft(_b, 7) +
                BitOperations.RotateLeft(_c, 12) + BitOperations.RotateLeft(_d, 18);
            return Fold(Fold(Fold(Fold(hash, _a), _b), _c), _d);
        }

        private static ulong Fold(ulong hash, ulong lane) => (hash ^ Round(0, lane)) * P1 + P4;
    }
}
