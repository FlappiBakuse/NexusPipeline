namespace NexusPipeline.Platform.Storage;

internal static class PathGuard
{
    internal static string Resolve(string root, string path)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        var fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path, root));
        var relative = Path.GetRelativePath(root, fullPath);
        if (Path.IsPathRooted(relative) || relative == ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException("path_outside_root");

        var volume = Path.GetPathRoot(fullPath)!;
        var current = volume;
        foreach (var part in fullPath[volume.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (OperatingSystem.IsWindows() && (part.EndsWith('.') || part.EndsWith(' ') || part.Contains(':')))
                throw new IOException("invalid_path_component");
            current = Path.Combine(current, part);
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("path_reparse_point");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
        return fullPath;
    }
}
