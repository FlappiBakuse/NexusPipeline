using System.Runtime.Versioning;
using System.Security.Cryptography;
using NexusPipeline.Core.Automation;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Emulation;

internal sealed record EmulatorInstalledSource(ExtensionInstalledMetadata Installed, string SdkVersion,
    string ContractFingerprint, byte[] ManifestBytes, Guid Activation);

[SupportedOSPlatform("windows")]
internal sealed class EmulatorInstalledReader(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
    PayloadApplyRoots roots, ExtensionActivator activator)
{
    internal EmulatorInstalledSource Open(string id, string capability)
    {
        if (database.InstanceId != instance.InstanceId) throw new IOException("emulator_extension_instance_unbound");
        var active = ReadActivation(id);
        var installed = ReadInstallation(id);
        using var stream = File.OpenRead(PathGuard.Resolve(installed.TargetPath, "manifest.json"));
        if (stream.Length is < 1 or > StrictJson.MaximumBytes) throw new IOException("emulator_manifest_changed");
        var bytes = new byte[checked((int)stream.Length)];
        stream.ReadExactly(bytes);
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != installed.Metadata.Package.ManifestSha256)
            throw new IOException("emulator_manifest_changed");
        var manifest = new ExtensionManifestAdmission(contracts).ReadCurrent(bytes, id);
        if (!manifest.Capabilities.Contains(capability, StringComparer.Ordinal) || !activator.IsPublished(id, active))
            throw new IOException("emulator_capability_unavailable");
        return new(installed.Metadata, manifest.SdkVersion, manifest.ContractFingerprint, bytes, active);
    }

    private Guid ReadActivation(string id)
    {
        var preference = new HostSettingsStore(database).Read().Values.Extensions.SingleOrDefault(item => item.ExtensionId == id);
#if NEXUS_FAST_BUILD
        if (!(preference?.Enabled ?? FastExtensionPayloads.ForApplication(roots.HostPayloadRoot, contracts).ContainsKey(id)))
#else
        if (preference?.Enabled != true)
#endif
            throw new IOException("emulator_extension_disabled");
        var active = activator.ReadPublishedScopes().SingleOrDefault(item => item.ExtensionId == id)
            ?? throw new IOException("emulator_extension_inactive");
        return active.ActivationId;
    }

    private RuntimeExtensionEvidence ReadInstallation(string id)
    {
        var installed = new ExtensionInstallations(database, contracts, roots).ReadRuntime(id)
            ?? throw new IOException("emulator_extension_not_installed");
        if (!installed.Metadata.IsInstalled) throw new IOException("emulator_extension_not_installed");
        return installed;
    }

    internal void RequireAndroid(AutomationScript script)
    {
        if (script.Kind == AutomationKind.Generic) return;
        _ = Open(script.ExtensionId ?? throw new IOException("emulator_android_unsupported"), "target.android");
    }

    internal void Require(EmulatorInstalledSource source)
    {
        if (!activator.IsPublished(source.Installed.ExtensionId, source.Activation))
            throw new IOException("emulator_activation_changed");
    }
}
