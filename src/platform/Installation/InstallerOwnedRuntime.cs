using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Installation;

internal sealed record InstallerOwnedSource(string Format, int Version, string Profile, ProcessIdentity SetupOwner,
    InstallationIdentity Identity, InstallerMetadataSnapshot Metadata, FileTreeSnapshot Application,
    IReadOnlyList<PhysicalTreeObject> ApplicationObjects);

[SupportedOSPlatform("windows")]
internal sealed class InstallerOwnedRuntime(InstallerPaths paths, string profile)
{
    internal TResult Use<TResult>(string root, ProcessIdentity setup, string workRoot, Func<InstallerOwnedSource, TResult> read,
        bool checkpoint)
    {
        InstallerCheckpointStore.RequireCaller(setup);
        InstallerRuntimeGate.RequireHeld(root);
        var destination = InstallationDestination.Inspect(root, paths);
        if (destination is not { Kind: InstallationDestinationKind.Owned, Identity: { State: "active" } identity })
            throw new IOException("installer_active_installation_required");
        RequireExternalRoot(destination.Root, workRoot, null);
        new InstallerRetainedRuntime(paths).RequireManager(checkpoint);
        var metadata = InstallerMetadataInventory.Capture(destination.Root, paths, "installation");
        InstallerRegistration.RequireNative(metadata, identity.ProductVersion);
        foreach (var name in new[] { ApplicationTree.HostEntry, ApplicationTree.LauncherEntry, ApplicationTree.MaintenanceEntry, ApplicationTree.DesktopEntry })
            ExclusiveProgramAdmission.RequireStopped(Path.Combine(destination.Root, name), false);
        using var payload = InstallationPayload.Open(destination.Root, identity.ManifestSha256, profile, false);
        if (payload.RootIdentity != identity.RootIdentity) throw InstallationIdentityCodec.Invalid();
        var runtime = new InstallerRetainedRuntime(paths).RequireRuntime(identity);
        using var lease = InstanceLease.AcquireInstaller(runtime, new ContractReader(), setup);
        _ = new InstallerRuntimeAdmission(runtime, new(), new(destination.Root, Path.Combine(runtime.RuntimeRoot, "extensions")))
            .Open(lease, workRoot, null);
        if (!InstallerMetadataInventory.Equal(metadata, InstallerMetadataInventory.CaptureFrozen(metadata, paths, "installation")))
            throw InstallationIdentityCodec.Invalid();
        return read(new("nexus.installer.owned-source", 1, profile, setup, identity, metadata, payload.Snapshot, payload.Objects));
    }

    internal void RequireExternalRoot(string application, string requested, string? additional)
    {
        var root = Path.TrimEndingDirectorySeparator(PhysicalPathPolicy.NormalizeWithoutLinks(requested));
        foreach (var reserved in new[] { application, paths.ManagerRoot, additional })
        {
            if (reserved is null) continue;
            var other = Path.TrimEndingDirectorySeparator(PhysicalPathPolicy.NormalizeSyntax(reserved));
            if (IsInside(Path.GetRelativePath(root, other)) || IsInside(Path.GetRelativePath(other, root)))
                throw new IOException("installer_inspection_root_overlaps_installation");
        }
    }

    private static bool IsInside(string relative) => !Path.IsPathRooted(relative) && relative != ".." &&
        !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
}
