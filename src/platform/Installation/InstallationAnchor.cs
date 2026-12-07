using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Installation;

[SupportedOSPlatform("windows")]
internal sealed class InstallationAnchor
{
    internal const string RegistryPath = @"Software\NexusPipeline\Installer";
    internal const string IdentityFile = "identity.protected";
    internal const string WorkerFile = "nexus-installer-worker.exe";
    internal const string EngineEntry = "uninstall/unins000.exe";
    internal const string PublicUninstaller = "NexusPipeline.uninstall.exe";
    internal const string UninstallShortcut = "NexusPipeline Uninstall.lnk";
    private static readonly string[] Values = ["ApplicationRoot", "InstallationId", "IdentitySha256"];
    private readonly string _manager;
    private readonly string _registry;

    internal InstallationAnchor(string manager, string registry)
    {
        _manager = PhysicalPathPolicy.NormalizeWithoutLinks(manager);
        if (registry != RegistryPath && !(registry.StartsWith(@"Software\NexusPipeline\Tests\Installer\", StringComparison.Ordinal) &&
            Guid.TryParseExact(registry[(@"Software\NexusPipeline\Tests\Installer\").Length..], "N", out _)))
            throw new ArgumentException("installer_registry_scope_invalid");
        _registry = registry;
    }

    internal InstallationIdentity? Read(string applicationRoot, bool retainedEngineReplaced = false)
    {
        var root = PhysicalPathPolicy.NormalizeWithoutLinks(applicationRoot);
        PhysicalPathPolicy.NormalizeWithoutLinks(_manager);
        using var key = Registry.CurrentUser.OpenSubKey(_registry, writable: false);
        if (key is null)
        {
            if (File.Exists(_manager) || Directory.Exists(_manager) && Directory.EnumerateFileSystemEntries(_manager).Any())
                throw InstallationIdentityCodec.Invalid();
            return null;
        }
        if (key.GetSubKeyNames().Length != 0 || !key.GetValueNames().Order(StringComparer.Ordinal).SequenceEqual(Values.Order(StringComparer.Ordinal)) ||
            Values.Any(name => key.GetValueKind(name) != RegistryValueKind.String) ||
            key.GetValue("ApplicationRoot") is not string registered || !StringComparer.OrdinalIgnoreCase.Equals(root, registered) ||
            key.GetValue("InstallationId") is not string id || !Guid.TryParseExact(id, "D", out var installation) ||
            key.GetValue("IdentitySha256") is not string digest || !InstallationIdentityCodec.Digest(digest))
            throw InstallationIdentityCodec.Invalid();
        var bytes = ReadSealBytes();
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != digest) throw InstallationIdentityCodec.Invalid();
        var identity = InstallationIdentityCodec.Unseal(bytes, root);
        if (identity.InstallationId != installation) throw InstallationIdentityCodec.Invalid();
        RequireObjects(identity, retainedEngineReplaced);
        return identity;
    }

    internal InstallationIdentity ReadSeal(string root) => InstallationIdentityCodec.Unseal(ReadSealBytes(), root);

    internal InstallationIdentity? ReadSealIfPresent(string root) =>
        File.Exists(PathGuard.Resolve(_manager, IdentityFile)) ? ReadSeal(root) : null;

    internal void PublishRegistration(InstallationIdentity identity)
    {
        RequireObjects(identity);
        var root = identity.ApplicationRoot;
        var id = identity.InstallationId.ToString("D");
        using var key = Registry.CurrentUser.CreateSubKey(_registry);
        if (key.GetSubKeyNames().Length != 0 ||
            key.GetValueNames().Any(name => !Values.Contains(name) || key.GetValueKind(name) != RegistryValueKind.String) ||
            key.GetValue("InstallationId") is string existing && existing != id ||
            key.GetValue("ApplicationRoot") is string location && !StringComparer.OrdinalIgnoreCase.Equals(location, root))
            throw InstallationIdentityCodec.Invalid();
        var bytes = InstallationIdentityCodec.Seal(identity);
        AtomicFile.Write(_manager, IdentityFile, bytes);
        key.SetValue("ApplicationRoot", root, RegistryValueKind.String);
        key.SetValue("InstallationId", id, RegistryValueKind.String);
        key.SetValue("IdentitySha256", Convert.ToHexStringLower(SHA256.HashData(bytes)), RegistryValueKind.String);
    }

    internal void PublishUpdate(InstallerPaths paths, InstallationIdentity source, InstallationIdentity target)
    {
        var root = target.ApplicationRoot;
        var known = ReadSealBytes();
        var current = InstallationIdentityCodec.Unseal(known, root);
        if (current != source && current != target) throw InstallationIdentityCodec.Invalid();
        RequireObjects(current);
        using var key = Registry.CurrentUser.OpenSubKey(_registry, writable: true) ?? throw InstallationIdentityCodec.Invalid();
        if (key.GetSubKeyNames().Length != 0 || !key.GetValueNames().Order(StringComparer.Ordinal).SequenceEqual(Values.Order(StringComparer.Ordinal)) ||
            Values.Any(name => key.GetValueKind(name) != RegistryValueKind.String) ||
            key.GetValue("InstallationId") as string != target.InstallationId.ToString("D") ||
            !StringComparer.OrdinalIgnoreCase.Equals(key.GetValue("ApplicationRoot") as string, root))
            throw InstallationIdentityCodec.Invalid();
        using var native = OpenNative(paths, root, source.ProductVersion, target.ProductVersion, writable: true);
        native.SetValue("DisplayVersion", target.ProductVersion, RegistryValueKind.String);
        var bytes = current == target ? known : InstallationIdentityCodec.Seal(target);
        if (current != target) AtomicFile.Write(_manager, IdentityFile, bytes);
        key.SetValue("IdentitySha256", Convert.ToHexStringLower(SHA256.HashData(bytes)), RegistryValueKind.String);
    }

    internal static RegistryKey OpenNative(InstallerPaths paths, string root, string sourceVersion, string targetVersion, bool writable)
    {
        var key = Registry.CurrentUser.OpenSubKey(paths.UninstallRegistryKey, writable) ?? throw InstallationIdentityCodec.Invalid();
        if (key.GetValue("InstallLocation") is string location &&
            StringComparer.OrdinalIgnoreCase.Equals(Path.TrimEndingDirectorySeparator(location), root) &&
            key.GetValue("DisplayVersion") is string version && (version == sourceVersion || version == targetVersion) &&
            key.GetValue("UninstallString") is string command && StringComparer.OrdinalIgnoreCase.Equals(command,
                "\"" + Path.Combine(root, EngineEntry).Replace('/', '\\') + "\"")) return key;
        key.Dispose();
        throw InstallationIdentityCodec.Invalid();
    }

    internal byte[] ReadSealBytes()
    {
        var path = PathGuard.Resolve(_manager, IdentityFile);
        PhysicalObjectIdentity.RequireSingleLink(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 1 or > 65536) throw InstallationIdentityCodec.Invalid();
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        return bytes;
    }

    private void RequireObjects(InstallationIdentity identity, bool retainedEngineReplaced = false)
    {
        var root = identity.ApplicationRoot;
        var runtimeRoot = Path.Combine(root, "runtime");
        var runtime = new InstanceRoot(new ContractReader()).OpenExisting(runtimeRoot);
        if (PhysicalObjectIdentity.Read(root) != identity.RootIdentity || runtime.InstanceId != identity.RuntimeId ||
            PhysicalObjectIdentity.Read(runtimeRoot) != identity.RuntimeIdentity) throw InstallationIdentityCodec.Invalid();
        RequireFile(Path.Combine(_manager, WorkerFile), identity.Worker);
        var engine = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(root, EngineEntry));
        if (identity.State == "active" || !retainedEngineReplaced && (File.Exists(engine) || Directory.Exists(engine)))
            RequireFile(engine, identity.NativeEngine);
    }

    private static void RequireFile(string requestedPath, InstallerFile expected)
    {
        if (ReadFile(requestedPath) != expected) throw InstallationIdentityCodec.Invalid();
    }

    internal static InstallerFile ReadFile(string requestedPath)
    {
        var path = PhysicalPathPolicy.NormalizeWithoutLinks(requestedPath);
        PhysicalObjectIdentity.RequireSingleLink(path);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return new(input.Length, Convert.ToHexStringLower(SHA256.HashData(input)), PhysicalObjectIdentity.Read(input.SafeFileHandle));
    }
}
