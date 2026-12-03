using System.Buffers.Binary;
using System.Security.Cryptography;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Platform.Storage.Notifications;

internal sealed record NotificationPlanRecord(BlobReference Reference, ReadOnlyMemory<byte> Bytes);

internal sealed record NotificationPlanSegmentReference(string Sha256, int SizeBytes, int MemberCount)
{
    internal string RelativePath => $"blobs/notification-plans/{Sha256}.bin";
}

internal sealed record NotificationPlanSegmentBytes(NotificationPlanSegmentReference Reference, byte[] Bytes);

internal static class NotificationPlanSegment
{
    private const int Version = 1;
    private const int HeaderSize = 32;
    private const int EntrySize = 36;
    internal const int MaximumMembers = 64;
    internal const int MaximumSize = 8 * 1024 * 1024;
    private static ReadOnlySpan<byte> Magic => "NXNOTIFY"u8;

    internal static BlobReference ReferenceFor(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 1 or > StrictJson.MaximumBytes) throw Invalid();
        var digest = Digest(bytes);
        return new($"blobs/plans/{digest}.json", bytes.Length, digest);
    }

    internal static NotificationPlanSegmentBytes Encode(Guid instanceId, IEnumerable<NotificationPlanRecord> source)
    {
        var records = source.Take(MaximumMembers + 1).OrderBy(item => item.Reference.Sha256, StringComparer.Ordinal).ToArray();
        if (instanceId == Guid.Empty || records.Length is < 1 or > MaximumMembers ||
            records.Select(record => record.Reference.Sha256).Distinct(StringComparer.Ordinal).Count() != records.Length)
            throw Invalid();

        long size = HeaderSize + EntrySize * records.Length;
        foreach (var record in records)
        {
            if (ReferenceFor(record.Bytes.Span) != record.Reference) throw Invalid();
            size += record.Bytes.Length;
        }
        if (size > MaximumSize) throw Invalid();

        var output = new byte[(int)size];
        Magic.CopyTo(output);
        BinaryPrimitives.WriteInt32BigEndian(output.AsSpan(8), Version);
        _ = instanceId.TryWriteBytes(output.AsSpan(12, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteInt32BigEndian(output.AsSpan(28), records.Length);
        var cursor = HeaderSize + EntrySize * records.Length;
        for (var index = 0; index < records.Length; index++)
        {
            var record = records[index];
            var entry = output.AsSpan(HeaderSize + index * EntrySize, EntrySize);
            Convert.FromHexString(record.Reference.Sha256).CopyTo(entry);
            BinaryPrimitives.WriteInt32BigEndian(entry[32..], record.Bytes.Length);
            record.Bytes.Span.CopyTo(output.AsSpan(cursor));
            cursor += record.Bytes.Length;
        }
        return new(new(Digest(output), output.Length, records.Length), output);
    }

    internal static IReadOnlyDictionary<BlobReference, Range> Verify(Guid instanceId, NotificationPlanSegmentReference reference,
        ReadOnlySpan<byte> bytes)
    {
        RequireReference(reference);
        if (bytes.Length != reference.SizeBytes || Digest(bytes) != reference.Sha256 ||
            !bytes[..8].SequenceEqual(Magic) || BinaryPrimitives.ReadInt32BigEndian(bytes[8..]) != Version ||
            instanceId == Guid.Empty || new Guid(bytes.Slice(12, 16), bigEndian: true) != instanceId ||
            BinaryPrimitives.ReadInt32BigEndian(bytes[28..]) != reference.MemberCount) throw Invalid();

        var cursor = HeaderSize + EntrySize * reference.MemberCount;
        var members = new Dictionary<BlobReference, Range>(reference.MemberCount);
        string? previous = null;
        for (var index = 0; index < reference.MemberCount; index++)
        {
            var entry = bytes.Slice(HeaderSize + index * EntrySize, EntrySize);
            var digest = Convert.ToHexStringLower(entry[..32]);
            var length = BinaryPrimitives.ReadInt32BigEndian(entry[32..]);
            if (length is < 1 or > StrictJson.MaximumBytes || length > bytes.Length - cursor ||
                StringComparer.Ordinal.Compare(previous, digest) >= 0 || Digest(bytes.Slice(cursor, length)) != digest)
                throw Invalid();
            var member = new BlobReference($"blobs/plans/{digest}.json", length, digest);
            members.Add(member, cursor..(cursor + length));
            cursor += length;
            previous = digest;
        }
        if (cursor != bytes.Length) throw Invalid();
        return members;
    }

    internal static NotificationPlanSegmentReference VerifyUnindexed(Guid instanceId, ReadOnlySpan<byte> bytes, string? digest)
    {
        if (bytes.Length < HeaderSize) throw Invalid();
        var reference = new NotificationPlanSegmentReference(digest ?? Digest(bytes), bytes.Length,
            BinaryPrimitives.ReadInt32BigEndian(bytes[28..]));
        _ = Verify(instanceId, reference, bytes);
        return reference;
    }

    internal static void RequireReference(NotificationPlanSegmentReference reference)
    {
        if (reference.MemberCount is < 1 or > MaximumMembers || reference.SizeBytes > MaximumSize ||
            reference.SizeBytes < HeaderSize + (EntrySize + 1) * reference.MemberCount || reference.Sha256 is not { Length: 64 } ||
            reference.Sha256.Any(character => character is not (>= '0' and <= '9' or >= 'a' and <= 'f'))) throw Invalid();
    }

    private static IOException Invalid() => new("notification_plan_segment_invalid");
    private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
