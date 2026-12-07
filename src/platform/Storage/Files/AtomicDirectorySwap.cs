namespace NexusPipeline.Platform.Storage;

internal static class AtomicDirectorySwap
{
    internal static string StagingPath(string root, string target) => SidePath(root, target, ".staging");

    internal static void Recover(string root, string target)
    {
        var backup = SidePath(root, target, ".bak");
        target = PathGuard.Resolve(root, target);
        if (!Directory.Exists(backup)) return;
        if (Directory.Exists(target)) Directory.Delete(backup, recursive: true);
        else Directory.Move(backup, target);
    }

    internal static void Swap(string root, string target)
    {
        var staging = StagingPath(root, target);
        if (!Directory.Exists(staging)) throw new DirectoryNotFoundException(staging);
        var backup = SidePath(root, target, ".bak");
        Recover(root, target);
        target = PathGuard.Resolve(root, target);
        if (Directory.Exists(target)) Directory.Move(target, backup);
        try { Directory.Move(staging, target); }
        catch
        {
            Recover(root, target);
            throw;
        }
        if (Directory.Exists(backup)) Directory.Delete(backup, recursive: true);
    }

    internal static void SwapOwned(string root, string name, IReadOnlyList<string> entries, Action publish)
    {
        var staging = StagingPath(root, name);
        var backup = SidePath(root, name, ".bak");
        foreach (var entry in entries)
        {
            _ = File.GetAttributes(PathGuard.Resolve(root, entry));
            _ = File.GetAttributes(PathGuard.Resolve(staging, entry));
        }
        ExclusiveDirectory.Create(backup);
        foreach (var entry in entries)
        {
            var target = PathGuard.Resolve(root, entry);
            Move(target, PathGuard.Resolve(backup, entry));
            Move(PathGuard.Resolve(staging, entry), target);
        }
        publish();
        RecoverOwned(root, name, entries, published: true);
    }

    internal static void RecoverOwned(string root, string name, IReadOnlyList<string> entries, bool published)
    {
        var staging = StagingPath(root, name);
        var backup = SidePath(root, name, ".bak");
        if (Directory.Exists(backup) && !published)
        {
            foreach (var entry in entries)
            {
                var original = PathGuard.Resolve(backup, entry);
                if (!File.Exists(original) && !Directory.Exists(original)) continue;
                var target = PathGuard.Resolve(root, entry);
                if (File.Exists(target) || Directory.Exists(target))
                    Move(target, PathGuard.Resolve(staging, entry));
                Move(original, target);
            }
        }
        if (Directory.Exists(backup)) OwnedDirectoryTree.DeleteDirectory(backup);
        if (Directory.Exists(staging)) OwnedDirectoryTree.DeleteDirectory(staging);
    }

    private static void Move(string source, string destination)
    {
        if (Directory.Exists(source)) Directory.Move(source, destination);
        else File.Move(source, destination);
    }

    private static string SidePath(string root, string target, string suffix) =>
        PathGuard.Resolve(root, PathGuard.Resolve(root, target) + suffix);
}
