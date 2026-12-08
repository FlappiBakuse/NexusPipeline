using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;

namespace NexusPipeline.Platform.Storage;

internal static class PathResourceClaims
{
    internal const string Prefix = "filesystem:path:";

    internal static ImmutableArray<ResourceClaim> Read(string target, ResourceClaimMode targetMode, bool includeDescendants)
    {
        if (!Enum.IsDefined(targetMode)) throw new ArgumentException("filesystem_claim_mode_invalid");
        var path = PathGuard.Resolve(target, target);
        if (path != target || Path.GetDirectoryName(path) is null) throw new IOException("configuration_edit_target_invalid");
        var claims = new List<ResourceClaim> { new(Key(path), targetMode) };
        for (var parent = Path.GetDirectoryName(path); parent is not null; parent = Path.GetDirectoryName(parent))
            claims.Add(new(Key(parent), ResourceClaimMode.Reference));
        if (includeDescendants && Directory.Exists(path))
        {
            var pending = new Stack<string>();
            pending.Push(path);
            var count = 1;
            while (pending.TryPop(out var directory))
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    if (++count > SnapshotBudget.Default.MaximumEntries) throw new IOException("configuration_file_claim_limit");
                    var child = PathGuard.Resolve(path, entry);
                    claims.Add(new(Key(child), targetMode));
                    if (Directory.Exists(child)) pending.Push(child);
                }
            }
        }
        return Merge(claims);
    }

    internal static ImmutableArray<ResourceClaim> ReadTree(string root, FileTreeSnapshot tree) =>
        Merge(Read(root, ResourceClaimMode.Reference, includeDescendants: false).Concat(
            FileTreePolicy.Freeze(tree).Entries.Where(entry => entry.RelativePath.Length != 0)
                .Select(entry => new ResourceClaim(Key(PathGuard.Resolve(root, entry.RelativePath)), ResourceClaimMode.Reference))));

    internal static ImmutableArray<ResourceClaim> Merge(IEnumerable<ResourceClaim> claims) =>
        claims.GroupBy(item => item.ResourceKey, StringComparer.Ordinal)
            .Select(group => new ResourceClaim(group.Key, group.Any(item => item.Mode == ResourceClaimMode.Mutation)
                ? ResourceClaimMode.Mutation : ResourceClaimMode.Reference))
            .OrderBy(item => item.ResourceKey, StringComparer.Ordinal).ToImmutableArray();

    private static string Key(string path)
    {
        var name = OperatingSystem.IsWindows() ? path.ToUpperInvariant() : path;
        return Prefix + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
    }
}
