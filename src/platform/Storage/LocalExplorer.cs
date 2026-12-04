using System.Diagnostics;
using System.Runtime.Versioning;

namespace NexusPipeline.Platform.Storage;

[SupportedOSPlatform("windows")]
internal static class LocalExplorer
{
    internal static ProcessStartInfo StartInfo(string root, string target, bool selectFile)
    {
        root = PhysicalPathPolicy.NormalizeWithoutLinks(root);
        target = PhysicalPathPolicy.NormalizeWithoutLinks(target);
        var relative = Path.GetRelativePath(root, target);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith("..\\", StringComparison.Ordinal))
            throw new IOException("local_resource_outside_root");
        if (!(selectFile ? File.Exists(target) : Directory.Exists(target)))
            throw new FileNotFoundException("local_resource_missing");
        return new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
        {
            Arguments = (selectFile ? "/select," : "") + '"' + Path.TrimEndingDirectorySeparator(target) + '"',
            UseShellExecute = false
        };
    }

    internal static void Open(string root, string target, bool selectFile)
    {
        using var protectedPath = DirectoryAttributeProtection.AcquireDirectories([selectFile ? Path.GetDirectoryName(target)! : target]);
        using var scope = DirectoryAttributeScope.Enter(protectedPath);
        using var process = Process.Start(StartInfo(root, target, selectFile));
    }
}
