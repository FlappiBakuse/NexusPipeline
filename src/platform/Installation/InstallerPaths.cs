using NexusPipeline.Platform.Storage;
using System.Runtime.Versioning;

namespace NexusPipeline.Platform.Installation;

[SupportedOSPlatform("windows")]
internal sealed record InstallerPaths(string ManagerRoot, string RegistryKey)
{
    internal string UninstallRegistryKey => @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" +
        (RegistryKey == InstallationAnchor.RegistryPath ? "NexusPipeline.PerUser" : "NexusPipeline.Tests." + TestScope()) + "_is1";

    internal string DesktopRoot => RegistryKey == InstallationAnchor.RegistryPath
        ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) : Path.Combine(Path.GetDirectoryName(ManagerRoot)!, "desktop");

    internal string GroupRoot => RegistryKey == InstallationAnchor.RegistryPath
        ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "NexusPipeline")
        : Path.Combine(Path.GetDirectoryName(ManagerRoot)!, "programs", "NexusPipeline");

    internal string[] Shortcuts() =>
        [PathGuard.Resolve(DesktopRoot, "NexusPipeline.lnk"), PathGuard.Resolve(GroupRoot, "NexusPipeline.lnk"),
            PathGuard.Resolve(GroupRoot, InstallationAnchor.UninstallShortcut)];

    internal void RequireShortcuts(string root)
    {
        foreach (var path in Shortcuts())
            if (File.Exists(path)) InstallerShortcut.Require(path, root);
    }

    private string TestScope()
    {
        const string prefix = @"Software\NexusPipeline\Tests\Installer\";
        if (!RegistryKey.StartsWith(prefix, StringComparison.Ordinal) || !Guid.TryParseExact(RegistryKey[prefix.Length..], "N", out _))
            throw InstallationIdentityCodec.Invalid();
        return RegistryKey[prefix.Length..];
    }

    internal static InstallerPaths Current()
    {
#if NEXUS_TEST_HOST
        return InstallerTestPaths.Current();
#else
        return new(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "NexusPipeline", "installer"), InstallationAnchor.RegistryPath);
#endif
    }

}
