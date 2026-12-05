using System.Runtime.Versioning;

namespace NexusPipeline.Platform.Storage.Installation;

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
