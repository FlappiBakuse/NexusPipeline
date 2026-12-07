using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Installation;

[SupportedOSPlatform("windows")]
internal static class InstallerRuntimeRemoval
{
    internal static string Runtime(string root) => Path.Combine(root, "runtime");
    internal static string Retired(string root) => Path.Combine(root, ".nexus-uninstall-data");

    internal static void RemoveVolatile(RuntimeInstance instance, InstanceLease lease, InstallationIdentity identity)
    {
        InstallerRuntimeGate.RequireHeld(identity.ApplicationRoot);
        lease.VerifyHeld(instance);
        if (instance.InstanceId != identity.RuntimeId || PhysicalObjectIdentity.Read(instance.RuntimeRoot) != identity.RuntimeIdentity)
            throw InstallationIdentityCodec.Invalid();
        var layout = new RuntimeLayout(instance);
        foreach (var path in new[] { layout.Temp, layout.DesktopProfile })
            OwnedDirectoryTree.DeleteDirectory(PathGuard.Resolve(instance.RuntimeRoot, path));
    }

    private static void RequireRoot(string root, PhysicalObjectIdentity expected)
    {
        if (!Directory.Exists(root) || PhysicalObjectIdentity.Read(root) != expected)
            throw new IOException("installer_data_objects_changed");
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.TryPop(out var directory))
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                if (Directory.Exists(PathGuard.Resolve(root, path))) pending.Push(path);
    }

    internal static void Verify(InstallerDataIntent intent, bool removed)
    {
        var source = Runtime(intent.Root); var retired = Retired(intent.Root);
        if (removed)
        {
            if (Exists(source) || Exists(retired)) throw new IOException("installer_data_removal_pending");
            return;
        }
        var identity = InstallationIdentityCodec.Unseal(intent.Installation, intent.Root);
        if (Exists(source))
        {
            if (Exists(retired)) throw InstallationIdentityCodec.Invalid();
            var runtime = new InstanceRoot(new()).OpenExisting(source);
            if (runtime.InstanceId != identity.RuntimeId) throw InstallationIdentityCodec.Invalid();
            RequireRoot(source, identity.RuntimeIdentity);
        }
        else if (Exists(retired)) RequireRoot(retired, identity.RuntimeIdentity);
    }

    internal static void Remove(InstallerDataIntent intent)
    {
        InstallerRuntimeGate.RequireHeld(intent.Root);
        Verify(intent, false);
        var identity = InstallationIdentityCodec.Unseal(intent.Installation, intent.Root);
        var source = Runtime(intent.Root); var retired = Retired(intent.Root);
        if (Exists(source))
            PhysicalObjectMove.MoveVerified(new(source, identity.RootIdentity, identity.RuntimeIdentity,
                retired, identity.RootIdentity, FileObjectKind.Directory), null);
        if (!Exists(retired)) return;
        OwnedDirectoryTree.DeleteDirectory(retired);
        Verify(intent, removed: true);
    }

    private static bool Exists(string path)
    {
        PhysicalPathPolicy.NormalizeWithoutLinks(path);
        return File.Exists(path) || Directory.Exists(path);
    }
}
