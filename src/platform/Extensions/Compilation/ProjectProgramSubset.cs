using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
internal sealed class ProjectProgramSubset : IDisposable
{
    private readonly List<IDisposable> _held = [];
    private readonly Dictionary<string, PhysicalObjectIdentity> _directories = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<TreeReadLease> _trees = [];
    internal IReadOnlyList<string> IncludedPaths { get; private set; } = [];
    internal ArchivedFileTree Archive { get; private set; } = null!;

    internal static ProjectProgramSubset Capture(string root, IReadOnlyList<string> included, ResourceLeaseManager manager,
        ResourceOperationLease? actualRoot, CancellationToken cancellation)
    {
        var result = new ProjectProgramSubset();
        ProjectSubsetPolicy.Require("", included);
        try { result.CaptureCore(root, included, manager, actualRoot, cancellation); return result; }
        catch { result.Dispose(); throw; }
    }

    private void CaptureCore(string root, IReadOnlyList<string> included, ResourceLeaseManager manager,
        ResourceOperationLease? actualRoot, CancellationToken cancellation)
    {
        root = PhysicalPathPolicy.NormalizeWithoutLinks(root);
        if (!Directory.Exists(root)) throw Changed();
        IncludedPaths = included.Order(StringComparer.Ordinal).ToArray();
        var entries = new Dictionary<string, FileTreeEntry>(StringComparer.OrdinalIgnoreCase);
        var identities = new Dictionary<string, PhysicalTreeObject>(StringComparer.OrdinalIgnoreCase);
        void DirectoryEntry(string relative)
        {
            var path = relative.Length == 0 ? root : Path.Combine(root, relative);
            path = PhysicalPathPolicy.NormalizeWithoutLinks(path);
            if (_directories.ContainsKey(path)) return;
            if (entries.Count >= 4096) throw new IOException("project_resource_subset_limit");
            _held.Add(StableDirectoryLease.Acquire(path)); var identity = PhysicalObjectIdentity.Read(path); _directories.Add(path, identity);
            entries.Add(relative, new(relative, FileObjectKind.Directory, 0, null)); identities.Add(relative, new(relative, identity));
        }
        DirectoryEntry("");
        var scanner = new FileTreeScanner(SnapshotBudget.Default);
        var contents = new HashSet<BlobReference>();
        long total = 0;
        foreach (var relative in IncludedPaths)
        {
            cancellation.ThrowIfCancellationRequested();
            var path = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(root, relative));
            for (var offset = relative.IndexOf('/'); offset >= 0; offset = relative.IndexOf('/', offset + 1))
                DirectoryEntry(relative[..offset]);
            var tree = TreeReadLease.Capture(path, _directories[Path.GetDirectoryName(path)!], scanner, cancellation,
                "project.source.hash", out var captured, null);
            _held.Add(tree);
            _trees.Add(tree);
            if (captured.Snapshot.Shape == FileObjectKind.Missing) throw Changed();
            var claims = PhysicalResourceAdmission.ReadTree(path, captured.Snapshot);
            foreach (var batch in claims.Chunk(4096)) _held.Add(ProjectReadLease.Acquire(manager, batch, actualRoot));
            var capturedIdentities = captured.Objects.ToDictionary(item => item.RelativePath, item => item.Identity);
            foreach (var entry in captured.Snapshot.Entries)
            {
                var name = ProjectSubsetPolicy.Combine(relative, entry.RelativePath);
                if (entry.RelativePath.Length == 0) name = relative;
                if (!entries.TryAdd(name, entry with { RelativePath = name }) ||
                    !identities.TryAdd(name, new(name, capturedIdentities[entry.RelativePath]))) throw Changed();
                total = checked(total + entry.SizeBytes);
                if (entries.Count > 4096 || total > 1_073_741_824) throw new IOException("project_resource_subset_limit");
                if (entry.Kind == FileObjectKind.File) contents.Add(BlobReference.Content(entry.Sha256!, entry.SizeBytes));
            }
        }
        Archive = new(new(FileObjectKind.Directory, entries.Values.OrderBy(value => value.RelativePath, StringComparer.Ordinal).ToArray()),
            identities.Values.OrderBy(value => value.RelativePath, StringComparer.Ordinal).ToArray(), contents.ToArray());
        ProjectSubsetPolicy.RequireClosure(Archive, included);
        RequireCurrent();
    }

    internal void RequireCurrent()
    {
        foreach (var (path, identity) in _directories) if (PhysicalObjectIdentity.Read(path) != identity) throw Changed();
        foreach (var tree in _trees) { using var current = tree.Borrow(); }
    }
    public void Dispose() { for (var index = _held.Count - 1; index >= 0; index--) _held[index].Dispose(); _held.Clear(); }
    private static IOException Changed() => new("project_source_changed");
}

[SupportedOSPlatform("windows")]
internal static class ProjectResourceSubset
{
    internal static PhysicalObjectIdentity DirectoryIdentity(string path) =>
        Directory.Exists(path) ? PhysicalObjectIdentity.Read(path) : throw Changed();

    internal static void Verify(string root, PhysicalObjectIdentity rootIdentity, string relative,
        PhysicalObjectIdentity expected, CancellationToken cancellation)
    {
        PhysicalPathPolicy.ValidateRelativePath(relative);
        root = PhysicalPathPolicy.NormalizeWithoutLinks(root);
        if (DirectoryIdentity(root) != rootIdentity) throw Changed();
        var path = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(root, relative));
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            DirectoryIdentity(path) != expected) throw Changed();

        var pending = new Stack<DirectoryInfo>();
        pending.Push(new(path));
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        while (pending.TryPop(out var directory))
        {
            cancellation.ThrowIfCancellationRequested();
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0) throw Changed();
            foreach (var entry in directory.EnumerateFileSystemInfos("*", options))
            {
                cancellation.ThrowIfCancellationRequested();
                var attributes = entry.Attributes;
                if ((attributes & FileAttributes.ReparsePoint) != 0) throw Changed();
                if (entry is DirectoryInfo child) pending.Push(child);
            }
        }
        if (DirectoryIdentity(PhysicalPathPolicy.NormalizeWithoutLinks(path)) != expected) throw Changed();
    }

    private static IOException Changed() => new("project_source_changed");
}

internal static class ProjectSubsetPolicy
{
    internal static void Require(string? path, IReadOnlyList<string>? included)
    {
        if (path is null) throw Invalid();
        if (path.Length != 0) PhysicalPathPolicy.ValidateRelativePath(path);
        if (included is null) { if (path.Length == 0) throw Invalid(); return; }
        if (included.Count is < 1 or > 128 || included.Any(string.IsNullOrEmpty) ||
            included.Distinct(StringComparer.OrdinalIgnoreCase).Count() != included.Count) throw Invalid();
        foreach (var value in included)
        {
            PhysicalPathPolicy.ValidateRelativePath(value); PhysicalPathPolicy.ValidateRelativePath(Combine(path, value));
            if (included.Any(other => value.StartsWith(other + "/", StringComparison.OrdinalIgnoreCase))) throw Invalid();
        }
    }

    internal static string Combine(string parent, string path) => parent.Length == 0 ? path : parent + "/" + path;

    internal static void RequireClosure(ArchivedFileTree archive, IReadOnlyList<string> included)
    {
        if (archive.Snapshot.Shape != FileObjectKind.Directory || archive.OriginalObjects.Count != archive.Snapshot.Entries.Count ||
            archive.OriginalObjects.Select(value => value.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != archive.OriginalObjects.Count ||
            archive.OriginalObjects.Any(value => !archive.Snapshot.Entries.Any(entry => entry.RelativePath == value.RelativePath)) ||
            included.Any(path => !archive.Snapshot.Entries.Any(entry => entry.RelativePath == path))) throw Invalid();
        foreach (var entry in archive.Snapshot.Entries.Where(value => value.RelativePath.Length != 0))
            if (!included.Any(path => entry.RelativePath == path || entry.RelativePath.StartsWith(path + "/", StringComparison.Ordinal) ||
                entry.Kind == FileObjectKind.Directory && path.StartsWith(entry.RelativePath + "/", StringComparison.Ordinal))) throw Invalid();
    }

    private static IOException Invalid() => new("project_resource_subset_invalid");
}
