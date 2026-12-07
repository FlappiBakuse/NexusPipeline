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

    internal static string BackupPath(string root, string target) => SidePath(root, target, ".bak");

    internal static void Swap(string root, string target, bool remove)
    {
        var staging = StagingPath(root, target);
        var backup = BackupPath(root, target);
        var destination = PathGuard.Resolve(root, target);
        if (!remove && !Directory.Exists(staging)) throw new DirectoryNotFoundException(staging);
        if (Path.Exists(backup)) throw new IOException("directory_swap_recovery_pending");
        if (Directory.Exists(destination)) Directory.Move(destination, backup);
        else ExclusiveDirectory.Create(backup);
        if (!remove) Directory.Move(staging, destination);
    }

    internal static void Recover(string root, string target, bool published)
    {
        var backup = BackupPath(root, target);
        if (!Directory.Exists(backup)) return;
        if (published)
        {
            OwnedDirectoryTree.DeleteDirectory(backup);
            return;
        }
        var destination = PathGuard.Resolve(root, target);
        if (Directory.Exists(destination)) OwnedDirectoryTree.DeleteDirectory(destination);
        if (Directory.EnumerateFileSystemEntries(backup).Any()) Directory.Move(backup, destination);
        else Directory.Delete(backup);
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
        if (!published) RestoreOwned(root, name, entries);
        if (Directory.Exists(backup)) OwnedDirectoryTree.DeleteDirectory(backup);
        if (Directory.Exists(staging)) OwnedDirectoryTree.DeleteDirectory(staging);
    }

    internal static void RestoreOwned(string root, string name, IReadOnlyList<string> entries)
    {
        var backup = BackupPath(root, name);
        if (!Directory.Exists(backup)) return;
        var staging = StagingPath(root, name);
        foreach (var entry in entries)
        {
            var original = PathGuard.Resolve(backup, entry);
            var target = PathGuard.Resolve(root, entry);
            if (File.Exists(original))
            {
                if (File.Exists(target)) File.Replace(original, target, null);
                else File.Move(original, target);
            }
            else if (Directory.Exists(original))
            {
                if (Directory.Exists(target)) Directory.Move(target, PathGuard.Resolve(staging, entry));
                Directory.Move(original, target);
            }
        }
    }

    private static void Move(string source, string destination)
    {
        if (Directory.Exists(source)) Directory.Move(source, destination);
        else File.Move(source, destination);
    }

    private static string SidePath(string root, string target, string suffix) =>
        PathGuard.Resolve(root, PathGuard.Resolve(root, target) + suffix);
}
