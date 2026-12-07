using Microsoft.Win32;
using System.Runtime.Versioning;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Installation;

[SupportedOSPlatform("windows")]
internal sealed class InstallerRetainedRuntime(InstallerPaths paths)
{
    internal void RequireDestination(InstallationDestination destination)
    {
        if (destination is not { Kind: InstallationDestinationKind.Retained, Identity: { } identity })
            throw InstallationIdentityCodec.Invalid();
        using var uninstall = Registry.CurrentUser.OpenSubKey(paths.UninstallRegistryKey);
        if (uninstall is not null) throw InstallationIdentityCodec.Invalid();
        RequireManager();
        RequireRuntime(identity);
    }

    internal RuntimeInstance RequireRuntime(InstallationIdentity identity)
    {
        var runtime = new InstanceRoot(new ContractReader()).OpenExisting(Path.Combine(identity.ApplicationRoot, "runtime"));
        if (runtime.InstanceId != identity.RuntimeId || PhysicalObjectIdentity.Read(runtime.RuntimeRoot) != identity.RuntimeIdentity ||
            PhysicalObjectIdentity.Read(identity.ApplicationRoot) != identity.RootIdentity) throw InstallationIdentityCodec.Invalid();
        return runtime;
    }

    internal void Admit(InstallationIdentity identity, ProcessIdentity setup, string? workRoot)
    {
        if (string.IsNullOrWhiteSpace(workRoot)) throw new IOException("installer_runtime_inspection_required");
        InstallerRuntimeGate.RequireHeld(identity.ApplicationRoot);
        foreach (var name in new[] { ApplicationTree.HostEntry, ApplicationTree.LauncherEntry, ApplicationTree.MaintenanceEntry, ApplicationTree.DesktopEntry })
            ExclusiveProgramAdmission.RequireStopped(Path.Combine(identity.ApplicationRoot, name), false);
        var runtime = RequireRuntime(identity);
        using var lease = InstanceLease.AcquireInstaller(runtime, new ContractReader(), setup);
        _ = new InstallerRuntimeAdmission(runtime)
            .Open(lease, workRoot, identity);
    }

    internal void RequireManager()
    {
        if (File.Exists(paths.ManagerRoot)) throw InstallationIdentityCodec.Invalid();
        if (!Directory.Exists(paths.ManagerRoot)) return;
        foreach (var path in Directory.EnumerateFileSystemEntries(paths.ManagerRoot))
            if (Path.GetFileName(path) is not (InstallationAnchor.IdentityFile or InstallationAnchor.WorkerFile))
                throw InstallationIdentityCodec.Invalid();
    }
}

internal enum InstallationDestinationKind { New, Owned, Retained }
internal sealed record InstallationDestination(string Root, InstallationDestinationKind Kind, InstallationIdentity? Identity)
{
    [SupportedOSPlatform("windows")]
    internal static InstallationDestination Inspect(string requestedRoot, InstallerPaths paths)
    {
        var root = Path.TrimEndingDirectorySeparator(PhysicalPathPolicy.NormalizeWithoutLinks(requestedRoot));
        if (Path.GetDirectoryName(root) is null || root.StartsWith("\\\\", StringComparison.Ordinal) ||
            new DriveInfo(Path.GetPathRoot(root)!).DriveType != DriveType.Fixed || File.Exists(root))
            throw InstallationIdentityCodec.Invalid();
        var manager = Path.TrimEndingDirectorySeparator(PhysicalPathPolicy.NormalizeWithoutLinks(paths.ManagerRoot));
        if (Overlaps(root, manager)) throw InstallationIdentityCodec.Invalid();
        var identity = new InstallationAnchor(paths.ManagerRoot, paths.RegistryKey).Read(root);
        if (identity is null)
        {
            if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any()) throw InstallationIdentityCodec.Invalid();
            return new(root, InstallationDestinationKind.New, null);
        }
        if (identity.State == "active") return new(root, InstallationDestinationKind.Owned, identity);
        if (ApplicationTree.Roots.Any(name => File.Exists(Path.Combine(root, name)) || Directory.Exists(Path.Combine(root, name))))
            throw InstallationIdentityCodec.Invalid();
        return new(root, InstallationDestinationKind.Retained, identity);
    }

    private static bool Overlaps(string left, string right) => StringComparer.OrdinalIgnoreCase.Equals(left, right) ||
        left.StartsWith(right + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        right.StartsWith(left + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
}
