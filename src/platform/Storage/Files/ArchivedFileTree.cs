using NexusPipeline.Core.Configuration;
using System.Runtime.ExceptionServices;

namespace NexusPipeline.Platform.Storage;

public sealed record ArchivedFileTree(FileTreeSnapshot Snapshot, IReadOnlyList<PhysicalTreeObject> OriginalObjects,
    IReadOnlyList<BlobReference> Contents)
{
    public PhysicalObjectIdentity? OriginalIdentity => OriginalObjects.SingleOrDefault(item => item.RelativePath.Length == 0)?.Identity;

    internal static ArchivedFileTree FromSnapshot(FileTreeSnapshot snapshot, IReadOnlyList<PhysicalTreeObject> objects) =>
        new(snapshot, objects, Array.AsReadOnly(snapshot.Entries.Where(entry => entry.Kind == FileObjectKind.File)
            .Select(entry => BlobReference.Content(entry.Sha256!, entry.SizeBytes)).Distinct().ToArray()));

    internal static void Validate(ArchivedFileTree archive)
    {
        var snapshot = archive.Snapshot;
        var entries = new Dictionary<string, FileTreeEntry>(StringComparer.OrdinalIgnoreCase);
        var contents = new Dictionary<string, BlobReference>(StringComparer.Ordinal);
        if (!Enum.IsDefined(snapshot.Shape) || snapshot.Entries.Count > 4096 || archive.Contents.Count > 4096 ||
            snapshot.Entries.Any(entry => !entries.TryAdd(entry.RelativePath, entry)) ||
            archive.Contents.Any(blob => !contents.TryAdd(blob.Sha256, blob)))
            throw new IOException("file_tree_archive_invalid");
        if (snapshot.Shape == FileObjectKind.Missing)
        {
            if (snapshot.Entries.Count != 0 || archive.Contents.Count != 0) throw new IOException("file_tree_archive_invalid");
            return;
        }
        var root = entries.GetValueOrDefault("");
        if (root?.Kind != snapshot.Shape || snapshot.Shape == FileObjectKind.File && snapshot.Entries.Count != 1)
            throw new IOException("file_tree_archive_shape_invalid");
        long total = 0;
        var referenced = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in snapshot.Entries)
        {
            if (entry.RelativePath.Length != 0) PhysicalPathPolicy.ValidateRelativePath(entry.RelativePath);
            if (entry.Kind == FileObjectKind.Directory)
            {
                if (entry.SizeBytes != 0 || entry.Sha256 is not null) throw new IOException("file_tree_archive_directory_invalid");
            }
            else if (entry.Kind == FileObjectKind.File)
            {
                total = checked(total + entry.SizeBytes);
                if (entry.SizeBytes < 0 || total > 1_073_741_824 ||
                    entry.Sha256 is null || !contents.TryGetValue(entry.Sha256, out var blob) || blob.SizeBytes != entry.SizeBytes)
                    throw new IOException("file_tree_archive_content_invalid");
                referenced.Add(entry.Sha256!);
            }
            else throw new IOException("file_tree_archive_entry_invalid");
            if (entry.RelativePath.Length != 0)
            {
                var separator = entry.RelativePath.LastIndexOf('/');
                var parent = separator < 0 ? "" : entry.RelativePath[..separator];
                if (!entries.TryGetValue(parent, out var directory) || directory.RelativePath != parent || directory.Kind != FileObjectKind.Directory)
                    throw new IOException("file_tree_archive_parent_missing");
            }
        }
        if (contents.Keys.Any(digest => !referenced.Contains(digest)))
            throw new IOException("file_tree_archive_unreferenced_content");
    }
}

internal sealed class CleanupFailures
{
    private static readonly object Key = new();
    private readonly List<Exception> _failures = [];

    internal void Attempt(Action cleanup)
    {
        try { cleanup(); }
        catch (Exception error) { Add(error); }
    }

    internal void Add(Exception error) => _failures.Add(error);

    internal void Preserve(Exception? primary)
    {
        if (_failures.Count == 0) return;
        if (primary is not null)
        {
            primary.Data[Key] = Read(primary).Concat(_failures.Where(error => !ReferenceEquals(error, primary))).ToArray();
            return;
        }
        var first = _failures[0];
        if (_failures.Count > 1) first.Data[Key] = Read(first).Concat(_failures.Skip(1).Where(error => !ReferenceEquals(error, first))).ToArray();
        ExceptionDispatchInfo.Capture(first).Throw();
    }

    internal static IReadOnlyList<Exception> Read(Exception error) => error.Data[Key] as Exception[] ?? [];
}

internal sealed class HeldStorageResources : IDisposable
{
    private readonly List<IDisposable> _resources = [];

    internal void Add(IDisposable resource) => _resources.Add(resource);
    public void Dispose() => Release(null);

    internal void Release(Exception? primary)
    {
        var failures = new CleanupFailures();
        for (var index = _resources.Count - 1; index >= 0; index--) failures.Attempt(_resources[index].Dispose);
        _resources.Clear();
        failures.Preserve(primary);
    }
}

internal static class OwnedDirectoryTree
{
    internal static FileAttributes? Attributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    internal static void DeleteDirectory(string path)
    {
        path = PhysicalPathPolicy.NormalizeWithoutLinks(path);
        if (Attributes(path) is null) return;
        foreach (var child in Directory.EnumerateFileSystemEntries(path))
        {
            var entry = PhysicalPathPolicy.NormalizeWithoutLinks(child);
            if (Directory.Exists(entry)) DeleteDirectory(entry);
            else File.Delete(entry);
        }
        Directory.Delete(path);
    }
}
