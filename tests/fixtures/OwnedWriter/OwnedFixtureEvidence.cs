using System.Text.Json;

internal static class OwnedFixtureEvidence
{
    internal static void RequirePath(string path)
    {
        var root = Path.GetFullPath(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT") ?? throw new InvalidOperationException());
        var full = Path.GetFullPath(path);
        var extra = Environment.GetEnvironmentVariable("NEXUS_TEST_VOLUME_ROOT");
        if (!Path.IsPathFullyQualified(path) || !Inside(root, full) && (extra is null || !Inside(Path.GetFullPath(extra), full)))
            throw new IOException("fixture_path_outside_test_root");
        for (var current = full; current is not null; current = Path.GetDirectoryName(current))
        {
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new IOException("fixture_link_rejected");
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    internal static void WriteReport(string path, object report)
    {
        RequirePath(path);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        output.Write(JsonSerializer.SerializeToUtf8Bytes(report));
        output.Flush(flushToDisk: true);
    }

    private static bool Inside(string root, string full)
    {
        var relative = Path.GetRelativePath(root, full);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }
}
