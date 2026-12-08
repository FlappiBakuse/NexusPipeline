using System.Security.Cryptography;
using System.Text;
using System.Buffers;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Extensibility.Protocol;

namespace NexusPipeline.Platform.Storage;

public sealed record SnapshotBudget(int MaximumEntries, long MaximumTotalBytes)
{
    public static SnapshotBudget Default { get; } = new(4096, 1_073_741_824);
}

public sealed class FileTreeScanner(SnapshotBudget budget)
{
    public FileTreeSnapshot Capture(string selectedRoot, CancellationToken cancellationToken)
    {
        RequireBudget(cancellationToken);
        var root = PhysicalPathPolicy.NormalizeWithoutLinks(selectedRoot);
        return Scan(root, cancellationToken, null);
    }

    internal FileTreeSnapshot CaptureArchive(string selectedRoot, CancellationToken cancellationToken)
    {
        RequireBudget(cancellationToken);
        return Scan(PhysicalPathPolicy.NormalizeWithoutLinks(selectedRoot), cancellationToken, null);
    }

    internal ArchivedFileTree CaptureArchive(string selectedRoot, RuntimePayloadStore blobs, CancellationToken cancellationToken)
    {
        RequireBudget(cancellationToken);
        var root = PathGuard.Resolve(selectedRoot, selectedRoot);
        var snapshot = Scan(root, cancellationToken, null, blobs);
        return ArchivedFileTree.FromSnapshot(snapshot, PhysicalTreeIdentity.Capture(root, snapshot));
    }

    internal FileTreeSnapshot CaptureProtected(string root, TreeReadLease.CaptureSources sources, CancellationToken cancellationToken)
    {
        RequireBudget(cancellationToken);
        return Scan(root, cancellationToken, sources);
    }

    private void RequireBudget(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (budget.MaximumEntries < 1 || budget.MaximumTotalBytes < 0)
            throw new ArgumentException("Invalid snapshot budget");
    }

    private FileTreeSnapshot Scan(string root, CancellationToken cancellationToken, TreeReadLease.CaptureSources? sources,
        RuntimePayloadStore? blobs = null)
    {
        FileAttributes attributes;
        try { attributes = File.GetAttributes(root); }
        catch (FileNotFoundException) { return new(FileObjectKind.Missing, []); }
        catch (DirectoryNotFoundException) { return new(FileObjectKind.Missing, []); }
        if ((attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("snapshot_link_rejected");
        var result = new List<FileTreeEntry>();
        long total = 0;
        var shape = (attributes & FileAttributes.Directory) != 0 ? FileObjectKind.Directory : FileObjectKind.File;
        ReadEntry(root, root, "", attributes, result, ref total, cancellationToken, sources, blobs);
        if (result.Select(entry => entry.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != result.Count)
            throw new IOException("snapshot_path_collision");
        return new(shape, Array.AsReadOnly(result.OrderBy(entry => Encoding.UTF8.GetBytes(entry.RelativePath), Utf8PathComparer.Instance).ToArray()));
    }

    private void ReadEntry(string root, string path, string relative, FileAttributes attributes,
        List<FileTreeEntry> result, ref long total, CancellationToken cancellationToken,
        TreeReadLease.CaptureSources? sources, RuntimePayloadStore? blobs)
    {
        if ((attributes & FileAttributes.Directory) == 0)
        {
            using var temporary = sources is null ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
            var source = temporary ?? sources!.OpenFile(path, relative);
            result.Add(ReadFile(source, relative, ref total, cancellationToken, sources, blobs));
            return;
        }
        sources?.HoldDirectory(path, relative);
        var lastWrite = Directory.GetLastWriteTimeUtc(path);
        result.Add(new(relative, FileObjectKind.Directory, 0, null));
        foreach (var child in Directory.EnumerateFileSystemEntries(path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Count >= budget.MaximumEntries) throw new IOException("snapshot_entry_limit");
            _ = PathGuard.Resolve(root, child);
            var childRelative = Path.GetRelativePath(root, child).Replace('\\', '/');
            ValidateRelativePath(childRelative);
            ReadEntry(root, child, childRelative, File.GetAttributes(child), result, ref total, cancellationToken, sources, blobs);
        }
        if (Directory.GetLastWriteTimeUtc(path) != lastWrite) throw new IOException("snapshot_source_changed");
    }

    private FileTreeEntry ReadFile(FileStream source, string relative, ref long total, CancellationToken cancellationToken,
        TreeReadLease.CaptureSources? sources, RuntimePayloadStore? blobs)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var length = source.Length;
        total = checked(total + length);
        if (total > budget.MaximumTotalBytes) throw new IOException("snapshot_byte_limit");
        if ((blobs ?? sources?.Blobs) is { } archive)
        {
            var archived = archive.CaptureFile(source, length, cancellationToken);
            return new(relative, FileObjectKind.File, length, archived.Sha256);
        }

        string digest;
        using (var timing = sources is null ? default : StartupProfile.Measure(sources.HashMeasurement))
            digest = HashFile(source, length, cancellationToken);
        return new(relative, FileObjectKind.File, length, digest);
    }

    private static string HashFile(FileStream source, long length, CancellationToken cancellationToken)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Clamp(length, 1, 65536));
        try
        {
            var remaining = length;
            while (remaining > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = source.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
                if (count == 0) throw new IOException("snapshot_source_changed");
                hasher.AppendData(buffer.AsSpan(0, count));
                remaining -= count;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        if (source.Length != length) throw new IOException("snapshot_source_changed");
        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    internal static void ValidateRelativePath(string relative)
    {
        PhysicalPathPolicy.ValidateRelativePath(relative);
    }

    private sealed class Utf8PathComparer : IComparer<byte[]>
    {
        internal static Utf8PathComparer Instance { get; } = new();
        public int Compare(byte[]? left, byte[]? right) => (left ?? []).AsSpan().SequenceCompareTo(right ?? []);
    }
}

internal static class FileTreeProtocol
{
    internal static FileTree ToWire(FileTreeSnapshot tree) => new()
    {
        Shape = tree.Shape.ToString().ToLowerInvariant(),
        Entries = tree.Entries.Select(entry => new FileTreeEntriesItem
        {
            RelativePath = entry.RelativePath, Kind = entry.Kind.ToString().ToLowerInvariant(), SizeBytes = entry.SizeBytes, Sha256 = entry.Sha256
        }).ToArray()
    };

    internal static ArchivedFileTree FromWire(FileTree tree, IReadOnlyList<PhysicalTreeObject> identities)
    {
        var entries = Array.AsReadOnly(tree.Entries.Select(item => new FileTreeEntry(item.RelativePath,
            Enum.Parse<FileObjectKind>(item.Kind, true), item.SizeBytes, item.Sha256)).ToArray());
        var contents = Array.AsReadOnly(entries.Where(item => item.Kind == FileObjectKind.File).Select(item =>
            new BlobReference($"blobs/content/{item.Sha256}.bin", item.SizeBytes, item.Sha256!)).Distinct().ToArray());
        return new(new(Enum.Parse<FileObjectKind>(tree.Shape, true), entries), identities, contents);
    }

    internal static ExecutionValuesPhysicalIdentity ToWire(PhysicalObjectIdentity identity) => new()
        { VolumeSerial = identity.VolumeSerial, FileId = identity.FileId };
    internal static PhysicalObjectIdentity FromWire(ExecutionValuesPhysicalIdentity identity) => new(identity.VolumeSerial, identity.FileId);
}
