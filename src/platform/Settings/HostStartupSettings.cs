using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Windows;

namespace NexusPipeline.Platform.Settings;

[SupportedOSPlatform("windows")]
public static class HostStartupSettings
{
    public static HostSettingsService Create(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ResourceLeaseManager resources, RecoveryIndex recovery)
        => Create(instance, database, lease, resources, recovery, null, null);

    internal static HostSettingsService Create(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ResourceLeaseManager resources, RecoveryIndex recovery, RuntimeConfigStore? config, SettingsStartupValues? startup)
    {
        if (lease.IsSimulation)
        {
            var values = new HostSettingsStore(database).Read().Values;
            return new(instance, database, lease, resources, startup ?? new(values.Desktop.Mode, values.Service, values.Updates.PluginSource, default), null)
                { Config = config };
        }
        var host = PhysicalPathPolicy.RuntimeProcessPath();
        var executable = host;
        var imageSha256 = lease.ExecutorIdentity.ReadCurrent().ImageSha256;
        var manifestPath = Path.Combine(Path.GetDirectoryName(host)!, ApplicationTree.ManifestPath);
        if (StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(host), ApplicationTree.HostEntry) && File.Exists(manifestPath))
        {
            manifestPath = PhysicalPathPolicy.NormalizeWithoutLinks(manifestPath);
            using var manifest = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (manifest.Length is < 1 or > StrictJson.MaximumBytes) throw ApplicationTree.Changed();
            var bytes = new byte[checked((int)manifest.Length)]; manifest.ReadExactly(bytes);
            var launcher = ApplicationManifest.Read(new(), bytes, null).Files.Single(file => file.RelativePath == ApplicationTree.LauncherEntry);
            executable = Path.Combine(Path.GetDirectoryName(host)!, ApplicationTree.LauncherEntry);
            imageSha256 = launcher.Sha256!;
        }
        return CreateForInstallation(instance, database, lease, resources, recovery, executable, new StartupRegistrationEffects(),
            imageSha256, config, startup);
    }

    internal static HostSettingsService CreateForInstallation(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ResourceLeaseManager resources, RecoveryIndex recovery, string executable, IStartupRegistrationEffects effects,
        string? imageSha256, RuntimeConfigStore? config, SettingsStartupValues? startup)
    {
        using var process = JobNative.OpenProcess(0x1000, false, Environment.ProcessId);
        var identity = ProcessIdentityReader.ReadMetadata(process, Environment.ProcessId);
        executable = PhysicalPathPolicy.NormalizeWithoutLinks(executable);
        using var image = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
        var definition = new StartupRegistrationDefinition(instance.InstanceId, Guid.NewGuid(), identity.UserSid, executable,
            ["desktop", "--runtime-root", instance.RuntimeRoot, "--port", "saved"],
            PhysicalPathPolicy.NormalizeWithoutLinks(Path.GetDirectoryName(executable)!), DateTimeOffset.UtcNow);
        var template = new StartupRegistrationCommand(definition, imageSha256 ?? Convert.ToHexStringLower(SHA256.HashData(image)));
        var coordinator = new StartupRegistrationCoordinator(instance, database, lease, recovery, effects, template, null);
        var values = new HostSettingsStore(database).Read().Values;
        return new(instance, database, lease, resources, startup ?? new(values.Desktop.Mode, values.Service, values.Updates.PluginSource, default),
            coordinator) { Config = config };
    }
}
