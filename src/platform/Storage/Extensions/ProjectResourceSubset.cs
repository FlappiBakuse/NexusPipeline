using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;

namespace NexusPipeline.Platform.Storage.Extensions;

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
