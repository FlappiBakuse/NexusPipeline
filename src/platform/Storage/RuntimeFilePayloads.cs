using System.Buffers;
using System.Security.Cryptography;

namespace NexusPipeline.Platform.Storage;

internal sealed class RuntimeFilePayloads(string directory, string extension)
{
    internal const string DirectoryName = "payload-files";
    internal static string DirectoryFor(RuntimeInstance instance) => Path.Combine(new RuntimeLayout(instance).Temp, DirectoryName);

    internal string PathFor(BlobReference reference)
    {
        if (!reference.HasValidDigest() || reference != BlobReference.Content(reference.Sha256, reference.SizeBytes) ||
            reference.SizeBytes is < 0 or > 1_073_741_824) throw new IOException("runtime_file_payload_reference_invalid");
        return PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(directory, reference.Sha256 + extension));
    }

    internal static FileStream OpenSource(string path)
    {
        path = PhysicalPathPolicy.NormalizeWithoutLinks(path);
        if (!OperatingSystem.IsWindows())
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
        var input = PhysicalObjectIdentity.OpenContentRead(path);
        try
        {
            _ = PhysicalObjectIdentity.ReadSingleLinkLength(input.SafeFileHandle);
            return input;
        }
        catch { input.Dispose(); throw; }
    }

    internal FileStream? TryOpen(BlobReference reference, bool verifyDigest = true)
    {
        var path = PathFor(reference);
        if (!File.Exists(path)) return null;
        var input = OpenSource(path);
        try
        {
            if (input.Length != reference.SizeBytes ||
                verifyDigest && Convert.ToHexStringLower(SHA256.HashData(input)) != reference.Sha256)
                throw new IOException("runtime_file_payload_digest_mismatch");
            input.Position = 0;
            return input;
        }
        catch { input.Dispose(); throw; }
    }

    internal BlobReference Save(Stream source, long length, BlobReference? expected, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (length is < 0 or > 1_073_741_824 || expected is not null && expected.SizeBytes != length)
            throw new IOException("runtime_file_payload_size_invalid");
        Directory.CreateDirectory(PhysicalPathPolicy.NormalizeWithoutLinks(directory));
        using var parent = OperatingSystem.IsWindows() ? StableDirectoryLease.Acquire(directory) : null;
        var staging = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        var created = false;
        try
        {
            string digest;
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.SequentialScan))
            {
                created = true;
                digest = Copy(source, output, length, cancellation);
            }
            var reference = BlobReference.Content(digest, length);
            if (expected is not null && expected != reference) throw new IOException("runtime_file_payload_source_changed");
            var destination = PathFor(reference);
            cancellation.ThrowIfCancellationRequested();
            try { File.Move(staging, destination); created = false; }
            catch (IOException) when (File.Exists(destination))
            {
                using var existing = TryOpen(reference) ?? throw new IOException("runtime_file_payload_missing");
            }
            return reference;
        }
        finally { if (created) File.Delete(staging); }
    }

    internal static string Copy(Stream source, Stream output, long length, CancellationToken cancellation)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            for (var remaining = length; remaining > 0;)
            {
                cancellation.ThrowIfCancellationRequested();
                var size = source.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                if (size == 0) throw new IOException("runtime_file_payload_source_changed");
                output.Write(buffer, 0, size);
                hash.AppendData(buffer.AsSpan(0, size));
                remaining -= size;
            }
            if (source.ReadByte() != -1) throw new IOException("runtime_file_payload_source_changed");
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
