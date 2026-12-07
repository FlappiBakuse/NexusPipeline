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

    private static string SidePath(string root, string target, string suffix) =>
        PathGuard.Resolve(root, PathGuard.Resolve(root, target) + suffix);
}
