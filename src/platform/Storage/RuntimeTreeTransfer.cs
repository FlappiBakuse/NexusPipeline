using System.ComponentModel;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Storage.Journals;

namespace NexusPipeline.Platform.Storage;

public sealed record ArchivedFileTree(FileTreeSnapshot Snapshot, IReadOnlyList<PhysicalTreeObject> OriginalObjects,
    IReadOnlyList<BlobReference> Contents)
{
    public PhysicalObjectIdentity? OriginalIdentity => OriginalObjects.SingleOrDefault(item => item.RelativePath.Length == 0)?.Identity;
}

public sealed class RuntimeTreeTransfer(FileTreeScanner scanner, RuntimePayloadStore blobs)
{
    internal string? InspectRestorationSource(ArchivedFileTree archive)
    {
        var missing = false;
        foreach (var content in archive.Contents)
        {
            try { blobs.Verify(content); }
            catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException ||
                error.InnerException is Win32Exception { NativeErrorCode: 2 or 3 }) { missing = true; }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { return "configuration_backup_unverified"; }
        }
        return missing ? "configuration_original_lost" : null;
    }

    internal void MaterializePackage(FrozenPayloadApply plan, string destination, CancellationToken cancellation) =>
        Extensions.ExtensionPackageMaterializer.Materialize(blobs, plan, destination, cancellation);

    public ArchivedFileTree Capture(string requestedSource, CancellationToken cancellationToken)
    {
        var source = PhysicalPathPolicy.NormalizeWithoutLinks(requestedSource);
        cancellationToken.ThrowIfCancellationRequested();
        try { _ = File.GetAttributes(source); }
        catch (FileNotFoundException) { return new(new(FileObjectKind.Missing, []), [], []); }
        catch (DirectoryNotFoundException) { return new(new(FileObjectKind.Missing, []), [], []); }
        var parent = Path.GetDirectoryName(source) ?? throw new IOException("file_tree_archive_root_invalid");
        using var held = CaptureProtected(source, PhysicalObjectIdentity.Read(parent), cancellationToken, out var archive);
        return archive;
    }

    internal TreeReadLease CaptureProtected(string source, PhysicalObjectIdentity parentIdentity,
        CancellationToken cancellationToken, out ArchivedFileTree archive)
    {
        var lease = TreeReadLease.Capture(source, parentIdentity, scanner, cancellationToken, "configuration.capture.hash", out var captured, blobs);
        try
        {
            var contents = captured.Snapshot.Entries.Where(entry => entry.Kind == FileObjectKind.File)
                .Select(entry => new BlobReference($"blobs/content/{entry.Sha256}.bin", entry.SizeBytes, entry.Sha256!)).Distinct().ToArray();
            archive = new(captured.Snapshot, captured.Objects, Array.AsReadOnly(contents));
            return lease;
        }
        catch { lease.Dispose(); throw; }
    }

    internal ArchivedFileTree Inspect(string requestedSource, CancellationToken cancellation)
    {
        var source = PhysicalPathPolicy.NormalizeWithoutLinks(requestedSource);
        var snapshot = scanner.CaptureArchive(source, cancellation);
        return new(snapshot, PhysicalTreeIdentity.Capture(source, snapshot), snapshot.Entries
            .Where(item => item.Kind == FileObjectKind.File).Select(item =>
                new BlobReference($"blobs/content/{item.Sha256}.bin", item.SizeBytes, item.Sha256!)).Distinct().ToArray());
    }

    internal ArchivedFileTree CaptureApplication(string requestedSource, CancellationToken cancellation)
    {
        var root = PhysicalPathPolicy.NormalizeWithoutLinks(requestedSource);
        using var held = StableDirectoryLease.Acquire(root);
        var entries = new List<FileTreeEntry> { new("", FileObjectKind.Directory, 0, null) };
        var objects = new List<PhysicalTreeObject> { new("", PhysicalObjectIdentity.Read(root)) };
        var files = new HashSet<BlobReference>();
        foreach (var name in ApplicationTree.Roots)
        {
            var child = Capture(Path.Combine(root, name), cancellation);
            entries.AddRange(child.Snapshot.Entries.Select(item => item with { RelativePath = Within(name, item.RelativePath) }));
            objects.AddRange(child.OriginalObjects.Select(item => item with { RelativePath = Within(name, item.RelativePath) }));
            files.UnionWith(child.Contents);
        }
        var snapshot = new FileTreeSnapshot(FileObjectKind.Directory,
            entries.OrderBy(item => item.RelativePath, StringComparer.Ordinal).ToArray());
        ApplicationTree.Validate(snapshot, complete: false);
        return new(snapshot, objects.OrderBy(item => item.RelativePath, StringComparer.Ordinal).ToArray(), files.ToArray());

        static string Within(string parent, string child) => child.Length == 0 ? parent : parent + "/" + child;
    }

    public PhysicalObjectIdentity? MaterializeNew(ArchivedFileTree archive, string requestedDestination, CancellationToken cancellationToken)

    {
        cancellationToken.ThrowIfCancellationRequested();
        archive = archive with { Snapshot = archive.Snapshot with { Entries = Array.AsReadOnly(archive.Snapshot.Entries.ToArray()) },
            Contents = Array.AsReadOnly(archive.Contents.ToArray()) };
        var destination = PhysicalPathPolicy.NormalizeWithoutLinks(requestedDestination);
        if (Configuration.ConfigurationFileTree.Attributes(destination) is not null) throw new IOException("file_tree_destination_not_empty");
        ValidateArchive(archive);
        var contents = archive.Contents.ToDictionary(blob => blob.Sha256, StringComparer.Ordinal);
        if (archive.Snapshot.Shape == FileObjectKind.Missing) return null;
        if (archive.Snapshot.Shape == FileObjectKind.File)
        {
            blobs.WriteFile(contents[archive.Snapshot.Entries[0].Sha256!], destination, cancellationToken);
            return PhysicalObjectIdentity.Read(destination);
        }
        ExclusiveDirectory.Create(destination);
        var identity = PhysicalObjectIdentity.Read(destination);
        try
        {
            foreach (var entry in archive.Snapshot.Entries.Where(entry => entry.RelativePath.Length != 0)
                .OrderBy(entry => entry.RelativePath.Count(character => character == '/')))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(destination, entry.RelativePath));
                if (entry.Kind == FileObjectKind.Directory) ExclusiveDirectory.Create(path);
                else blobs.WriteFile(contents[entry.Sha256!], path, cancellationToken);
            }
            return identity;
        }
        catch (Exception error)
        {
            var cleanup = new CleanupFailures();
            cleanup.Attempt(() =>
            {
                if (PhysicalObjectIdentity.Read(destination) == identity) Configuration.ConfigurationFileTree.DeleteDirectory(destination);
            });
            cleanup.Preserve(error);
            throw;
        }
    }

    internal static void ValidateArchive(ArchivedFileTree archive)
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
