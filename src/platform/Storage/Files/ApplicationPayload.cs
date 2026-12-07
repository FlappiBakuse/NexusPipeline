using NexusPipeline.Core.Configuration;
using System.Collections.Immutable;
using System.Text;

namespace NexusPipeline.Platform.Storage;

internal static class ApplicationTree
{
    internal const string HostEntry = "NexusPipeline.exe";
    internal const string LauncherEntry = "resources/desktop/NexusPipeline.Launcher.exe";
    internal const string MaintenanceEntry = "NexusPipeline.update.exe";
    internal const string DesktopEntry = "resources/desktop/NexusPipeline.Desktop.exe";
    internal const string DesktopArchive = "resources/desktop/resources/app.asar";
    internal const string ManifestPath = "resources/payload-manifest.json";
    internal static ImmutableArray<string> Roots { get; } =
        [HostEntry, MaintenanceEntry, "README.md", "resources"];
    private static readonly IComparer<byte[]> Utf8PathOrder = Comparer<byte[]>.Create((left, right)
        => left.AsSpan().SequenceCompareTo(right));

    internal static FileTreeSnapshot Capture(FileTreeScanner scanner, string requestedRoot, CancellationToken cancellation)
    {
        var root = PhysicalPathPolicy.NormalizeWithoutLinks(requestedRoot);
        if ((File.GetAttributes(root) & FileAttributes.Directory) == 0) throw Changed();
        var entries = new List<FileTreeEntry> { new("", FileObjectKind.Directory, 0, null) };
        foreach (var name in Roots)
        {
            var child = scanner.Capture(Path.Combine(root, name), cancellation);
            foreach (var entry in child.Entries)
                entries.Add(entry with { RelativePath = entry.RelativePath.Length == 0 ? name : name + "/" + entry.RelativePath });
        }
        var result = new FileTreeSnapshot(FileObjectKind.Directory,
            Array.AsReadOnly(entries.OrderBy(entry => Encoding.UTF8.GetBytes(entry.RelativePath), Utf8PathOrder).ToArray()));
        Validate(result, complete: false);
        return result;
    }

    internal static void Validate(FileTreeSnapshot snapshot, bool complete)
    {
        if (snapshot.Shape != FileObjectKind.Directory || snapshot.Entries.Count > 4096 ||
            snapshot.Entries.Where(entry => entry.Kind == FileObjectKind.File).Sum(entry => entry.SizeBytes) > 1073741824 ||
            snapshot.Entries.Any(entry => entry.RelativePath.Length != 0 && !Roots.Contains(entry.RelativePath.Split('/')[0], StringComparer.Ordinal)))
            throw Changed();
        foreach (var name in Roots)
        {
            var entry = snapshot.Entries.SingleOrDefault(entry => entry.RelativePath == name);
            if (entry is null ? complete : entry.Kind != (name == "resources" ? FileObjectKind.Directory : FileObjectKind.File))
                throw Changed();
        }
    }

    internal static IOException Changed() => new("maintenance_payload_tree_changed");
}
