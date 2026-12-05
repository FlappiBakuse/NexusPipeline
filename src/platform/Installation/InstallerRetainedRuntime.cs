using System.Runtime.Versioning;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Installation;

[SupportedOSPlatform("windows")]
internal sealed class InstallerRetainedRuntime(InstallerPaths paths)
{
    internal InstallationIdentity Read(InstallerCheckpoint frame)
    {
        var before = InstallerSnapshotCodec.Decode(frame.Before, frame.Root);
        if (!before.Ownership.Exists || before.Uninstall.Exists || before.Files.Length != 2 ||
            before.Files.Any(file => file.Role != "manager"))
            throw InstallationIdentityCodec.Invalid();
        var identity = new InstallerIdentityPublication(paths).Read(frame, original: true);
        var worker = before.Files.SingleOrDefault(file => file.Name == InstallationAnchor.WorkerFile);
        if (identity.State != "retained-data" || worker is null ||
            identity.Worker != new InstallerFile(worker.SizeBytes, worker.Sha256, worker.Identity))
            throw InstallationIdentityCodec.Invalid();
        return identity;
    }

    internal void RequireDestination(InstallationDestination destination, bool checkpoint)
    {
        if (destination is not { Kind: InstallationDestinationKind.Retained, Identity: { } identity })
            throw InstallationIdentityCodec.Invalid();
        var metadata = InstallerMetadataInventory.Capture(destination.Root, paths, "installation");
        if (metadata.Uninstall.Exists || metadata.Files.Length != 2 || metadata.Files.Any(file => file.Role != "manager"))
            throw InstallationIdentityCodec.Invalid();
        RequireManager(checkpoint);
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
        _ = new InstallerRuntimeAdmission(runtime, new(), new(identity.ApplicationRoot, Path.Combine(runtime.RuntimeRoot, "extensions")))
            .Open(lease, workRoot, identity);
    }

    internal void RequireManager(bool checkpoint)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(paths.ManagerRoot))
            if (Path.GetFileName(path) is not (InstallationAnchor.IdentityFile or InstallationAnchor.WorkerFile) &&
                !(checkpoint && Path.GetFileName(path) == "metadata-checkpoint" && Directory.Exists(path)))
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
