using Microsoft.Win32;
using System.Runtime.Versioning;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Windows;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Installation;

[SupportedOSPlatform("windows")]
internal sealed class InstallerUninstallation(InstallerPaths paths, string profile, IStartupRegistrationEffects? startupEffects)
{
    private readonly InstallerDataStore _data = new(paths, profile);

    internal ProcessIdentityLease HoldEngine(string root, string workerPath)
    {
        root = PhysicalPathPolicy.NormalizeWithoutLinks(root);
        var identity = _data.Exists ? InstallationIdentityCodec.Unseal(_data.Read(root).Installation, root) : ReadIdentity(root);
        var worker = Path.Combine(paths.ManagerRoot, InstallationAnchor.WorkerFile);
        var engine = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(root, InstallationAnchor.EngineEntry));
        using var registration = InstallationAnchor.OpenNative(paths, root, identity.ProductVersion, identity.ProductVersion, writable: false);
        if (identity.State != "active" || PhysicalObjectIdentity.Read(root) != identity.RootIdentity ||
            !StringComparer.OrdinalIgnoreCase.Equals(workerPath, worker)) throw InstallationIdentityCodec.Invalid();
        RequireFile(worker, identity.Worker);
        PhysicalObjectIdentity.RequireSingleLink(engine);
        var hold = ProcessIdentityLease.HoldImage(engine);
        try
        {
            if (hold.Sha256 != identity.NativeEngine.Sha256 ||
                PhysicalObjectIdentity.Read(engine) != identity.NativeEngine.Identity) throw InstallationIdentityCodec.Invalid();
            return hold;
        }
        catch { hold.Dispose(); throw; }
    }

    internal (string GuardName, bool PendingData) Check(string root, ProcessIdentity native)
    {
        if (_data.Exists)
        {
            var intent = ReadDataHandoff(root, native, finishing: false);
            _data.RequireStopped(intent, native);
            using var original = InstallationPayload.Open(root, InstallationIdentityCodec.Unseal(intent.Installation, root).ManifestSha256, profile, false);
            InstallerRuntimeRemoval.Verify(intent, false);
            return (InstallerRuntimeGate.Name(root), true);
        }
        var identity = ReadHandoff(root, native);
        RequireStopped(identity.ApplicationRoot);
        using var payload = InstallationPayload.Open(root, identity.ManifestSha256, profile, false);
        var instance = Runtime(identity);
        using var lease = InstanceLease.AcquireInstaller(instance, new ContractReader(), native);
        return (InstallerRuntimeGate.Name(root), false);
    }

    internal void DeleteData(string root, Guid transactionId, ProcessIdentity native, string workRoot)
    {
        if (transactionId == Guid.Empty) throw InstallationIdentityCodec.Invalid();
        InstallerRuntimeGate.RequireHeld(root);
        if (_data.Exists)
        {
            var saved = ReadDataHandoff(root, native, finishing: false);
            using var original = InstallationPayload.Open(root, InstallationIdentityCodec.Unseal(saved.Installation, root).ManifestSha256, profile, false);
            _data.Claim(saved, transactionId, native);
            InstallerRuntimeRemoval.Remove(saved);
            return;
        }
        var identity = ReadHandoff(root, native);
        RequireStopped(root);
        using var payload = InstallationPayload.Open(root, identity.ManifestSha256, profile, false);
        var instance = Runtime(identity);
        using var lease = InstanceLease.AcquireInstaller(instance, new ContractReader(), native);
        var ready = new InstallerRuntimeAdmission(instance).Open(lease, workRoot, null);
        DisableStartup(identity, instance, lease, ready, transactionId);
        if (ready?.Settings.Values.AutoStart == true)
            _ = new InstallerRuntimeAdmission(instance)
                .Open(lease, Path.Combine(workRoot, "after-startup"), null);
        // The native guard keeps normal Host admission closed while the runtime lease is released for removal.
        lease.Dispose();
        lease.WhenExecutionPublicationsReleased.GetAwaiter().GetResult();
        var intent = _data.Create(root, transactionId, identity, native);
        InstallerRuntimeRemoval.Remove(intent);
    }

    internal void FinishData(string root, Guid transactionId, ProcessIdentity native)
    {
        InstallerRuntimeGate.RequireHeld(root);
        var intent = ReadDataHandoff(root, native, finishing: true);
        InstallerRuntimeRemoval.Verify(intent, removed: true);
        RequireNativeRemoval(root, intent);
        _data.Claim(intent, transactionId, native);
        var identity = InstallationIdentityCodec.Unseal(intent.Installation, root);
        var seal = PathGuard.Resolve(paths.ManagerRoot, InstallationAnchor.IdentityFile);
        var worker = PathGuard.Resolve(paths.ManagerRoot, InstallationAnchor.WorkerFile);
        if (File.Exists(seal)) RequireFile(seal, intent.Seal);
        if (File.Exists(worker)) RequireFile(worker, identity.Worker);
        Registry.CurrentUser.DeleteSubKey(paths.RegistryKey, throwOnMissingSubKey: false);
        DeleteOwned(seal, intent.Seal);
        DeleteOwned(worker, identity.Worker);
        _data.Clear(intent);
        Directory.Delete(paths.ManagerRoot);

        void DeleteOwned(string path, InstallerFile file)
        {
            path = PathGuard.Resolve(paths.ManagerRoot, path);
            if (!File.Exists(path)) return;
            if (PhysicalObjectIdentity.Read(paths.ManagerRoot) != intent.ManagerIdentity)
                throw InstallationIdentityCodec.Invalid();
            RequireFile(path, file);
            File.Delete(path);
        }
    }

    internal InstallationIdentity KeepData(string root, Guid transactionId, ProcessIdentity native, string workRoot)
    {
        if (transactionId == Guid.Empty) throw InstallationIdentityCodec.Invalid();
        var identity = ReadHandoff(root, native);
        InstallerRuntimeGate.RequireHeld(root);
        RequireStopped(identity.ApplicationRoot);
        using var payload = InstallationPayload.Open(root, identity.ManifestSha256, profile, false);
        var instance = Runtime(identity);
        using var lease = InstanceLease.AcquireInstaller(instance, new ContractReader(), native);
        if (identity.State == "active")
        {
            var ready = new InstallerRuntimeAdmission(instance)
                .Open(lease, workRoot, null);
            DisableStartup(identity, instance, lease, ready, transactionId);
        }
        InstallerRuntimeRemoval.RemoveVolatile(instance, lease, identity);
        var retained = identity with { State = "retained-data" };
        new InstallationAnchor(paths.ManagerRoot, paths.RegistryKey).PublishRegistration(retained);
        return retained;
    }

    private InstallationIdentity ReadHandoff(string root, ProcessIdentity native)
    {
        if (_data.Exists) throw new IOException("installer_data_removal_pending");
        InstallerRuntimeGate.RequireCaller(native);
        var identity = ReadIdentity(root);
        RequireHandoff(identity, native, data: false, finishing: false);
        paths.RequireShortcuts(root);
        return identity;
    }

    private InstallationIdentity ReadIdentity(string root)
    {
        if (File.Exists(InstallerRegistration.Marker(root)) || File.Exists(InstallerExchange.Marker(root)))
            throw InstallationIdentityCodec.Invalid();
        var anchor = new InstallationAnchor(paths.ManagerRoot, paths.RegistryKey);
        return anchor.Read(root) ?? throw InstallationIdentityCodec.Invalid();
    }

    private void RequireHandoff(InstallationIdentity identity, ProcessIdentity native, bool data, bool finishing)
    {
        InstallerRuntimeGate.RequireCaller(native);
        foreach (var path in Directory.EnumerateFileSystemEntries(paths.ManagerRoot))
            if (Path.GetFileName(path) is not (InstallationAnchor.IdentityFile or InstallationAnchor.WorkerFile) &&
                !(data && Path.GetFileName(path) == InstallerDataStore.DirectoryName && Directory.Exists(path)))
                throw InstallationIdentityCodec.Invalid();
        var self = ProcessIdentityReader.Read(Environment.ProcessId);
        if (self.ImageSha256 != identity.Worker.Sha256 || native.ImageSha256 != identity.NativeEngine.Sha256)
            throw new IOException("installer_native_handoff_unverified");
        var worker = Path.Combine(paths.ManagerRoot, InstallationAnchor.WorkerFile);
        var engine = Path.Combine(identity.ApplicationRoot, InstallationAnchor.EngineEntry);
        if (!finishing || File.Exists(worker) || Directory.Exists(worker)) RequireFile(worker, identity.Worker);
        if (!finishing || File.Exists(engine) || Directory.Exists(engine)) RequireFile(engine, identity.NativeEngine);
        if (Directory.Exists(identity.ApplicationRoot) ? PhysicalObjectIdentity.Read(identity.ApplicationRoot) != identity.RootIdentity :
            !finishing || File.Exists(identity.ApplicationRoot)) throw InstallationIdentityCodec.Invalid();
    }

    private InstallerDataIntent ReadDataHandoff(string root, ProcessIdentity native, bool finishing)
    {
        var intent = _data.Read(root);
        var identity = InstallationIdentityCodec.Unseal(intent.Installation, root);
        RequireHandoff(identity, native, data: true, finishing);
        RequireStopped(root);
        var source = PathGuard.Resolve(paths.ManagerRoot, InstallationAnchor.IdentityFile);
        if (!finishing || File.Exists(source) || Directory.Exists(source)) RequireFile(source, intent.Seal);
        RequireRegistry(identity, intent.Seal.Sha256, finishing);
        return intent;
    }

    private void RequireRegistry(InstallationIdentity identity, string digest, bool finishing)
    {
        using var key = Registry.CurrentUser.OpenSubKey(paths.RegistryKey);
        if (key is null && finishing) return;
        if (key is null || key.GetSubKeyNames().Length != 0 || key.GetValueNames().Length != 3 ||
            key.GetValue("ApplicationRoot") as string != identity.ApplicationRoot ||
            key.GetValue("InstallationId") as string != identity.InstallationId.ToString("D") ||
            key.GetValue("IdentitySha256") as string != digest) throw InstallationIdentityCodec.Invalid();
    }

    private void RequireNativeRemoval(string root, InstallerDataIntent intent)
    {
        using var native = Registry.CurrentUser.OpenSubKey(paths.UninstallRegistryKey);
        var files = ApplicationTree.Roots.Select(name => PathGuard.Resolve(root, name))
            .Append(PathGuard.Resolve(root, "uninstall")).Append(PathGuard.Resolve(root, InstallationAnchor.PublicUninstaller))
            .Concat(paths.Shortcuts());
        if (native is not null || files.Any(path => File.Exists(path) || Directory.Exists(path)) ||
            PhysicalObjectIdentity.Read(paths.ManagerRoot) != intent.ManagerIdentity)
            throw new IOException("installer_native_removal_pending");
    }

    private static RuntimeInstance Runtime(InstallationIdentity identity)
    {
        var root = Path.Combine(identity.ApplicationRoot, "runtime");
        var instance = new InstanceRoot(new ContractReader()).OpenExisting(root);
        if (instance.InstanceId != identity.RuntimeId || PhysicalObjectIdentity.Read(root) != identity.RuntimeIdentity ||
            !File.Exists(Path.Combine(root, "instance.lock"))) throw InstallationIdentityCodec.Invalid();
        return instance;
    }

    private static void RequireFile(string path, InstallerFile expected)
    {
        if (InstallationAnchor.ReadFile(path) != expected) throw InstallationIdentityCodec.Invalid();
    }

    private static void RequireStopped(string root)
    {
        foreach (var name in new[] { ApplicationTree.HostEntry, ApplicationTree.LauncherEntry, ApplicationTree.MaintenanceEntry, ApplicationTree.DesktopEntry })
            ExclusiveProgramAdmission.RequireStopped(Path.Combine(root, name), false);
    }

    private void DisableStartup(InstallationIdentity identity, RuntimeInstance instance, InstanceLease lease,
        InstallerReadyRuntime? ready, Guid transactionId)
    {
        if (ready is null) return;
        var saved = ready.Settings;
        if (!saved.Values.AutoStart) return;
        var resources = new ResourceLeaseManager(new HostLifecycle(ready.Recovery, TimeProvider.System));
        var settings = HostStartupSettings.CreateForInstallation(instance, ready.Database, lease, resources, ready.Recovery,
            Path.Combine(identity.ApplicationRoot, ApplicationTree.HostEntry), startupEffects ?? new StartupRegistrationEffects(), null, null, null);
        var change = new HostSettingsChange(saved.Revision, saved.Values with { AutoStart = false });
        var operation = HostSettingsStore.Identity(transactionId, "installer:" + identity.InstallationId.ToString("D"), change);
        var result = settings.Save(operation, change, DateTimeOffset.UtcNow);
        if (result.StartupEffect?.State != StartupEffectState.Completed) throw new IOException("installer_startup_removal_unverified");
    }
}
