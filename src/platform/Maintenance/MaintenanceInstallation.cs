using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Win32;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Installation;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;

namespace NexusPipeline.Platform.Maintenance;

[SupportedOSPlatform("windows")]
internal sealed class MaintenanceInstallation(RuntimeInstance instance, ContractReader contracts)
{
    private sealed record Source(string Profile, byte[] Seal);
    private sealed record Commit(Guid OperationId, Guid JournalId, ProcessIdentity Host, byte[] Seal);
    private readonly RuntimePayloadStore _blobs = new(instance, contracts);

    internal BlobReference? Capture(string root, ArchivedFileTree before, string profile)
    {
        var paths = RegisteredPaths(root);
        if (paths is null) return null;
        RequireAvailable(paths, root);
        var anchor = Anchor(paths);
        var original = anchor.Read(root) ?? throw Invalid();
        RequireOriginalIdentity(original, root, before);
        using var native = InstallationAnchor.OpenNative(paths, root, original.ProductVersion, original.ProductVersion, writable: false);
        var seal = anchor.ReadSealBytes();
        if (InstallationIdentityCodec.Unseal(seal, root) != original) throw Invalid();
        return _blobs.PersistPlan(RuntimeDocumentFile.Encode(new Source(profile, seal)));
    }

    internal InstallationIdentity ReadOriginal(BlobReference reference, string root, ArchivedFileTree before, string? profile)
    {
        var source = Read<Source>(reference);
        if (source.Profile is not ("test" or "production") || profile is not null && source.Profile != profile) throw Invalid();
        var original = InstallationIdentityCodec.Unseal(source.Seal, root);
        RequireOriginalIdentity(original, root, before);
        return original;
    }

    internal void RequireOriginal(HostUpdateSource source, FrozenPayloadApply plan, string profile)
    {
        var root = plan.TargetPath;
        var paths = RegisteredPaths(root);
        if (source.Installation is null)
        {
            if (paths is not null) throw Invalid();
            return;
        }
        if (paths is null) throw Invalid();
        RequireAvailable(paths, root);
        var original = ReadOriginal(source.Installation, root, plan.Before, profile);
        if (Anchor(paths).Read(root) != original) throw Invalid();
        using var native = InstallationAnchor.OpenNative(paths, root, original.ProductVersion, original.ProductVersion, writable: false);
    }

    internal BlobReference? PrepareCommit(HostUpdateSource source, FrozenPayloadApply plan, string profile, ProcessIdentity? host = null)
    {
        RequireOriginal(source, plan, profile);
        if (source.Installation is null) return null;
        var original = ReadOriginal(source.Installation, plan.TargetPath, plan.Before, profile);
        var target = Target(original, source);
        var commit = new Commit(plan.OperationId, plan.JournalId, host ?? ProcessIdentityReader.Read(Environment.ProcessId),
            InstallationIdentityCodec.Seal(target));
        return _blobs.PersistPlan(RuntimeDocumentFile.Encode(commit));
    }

    internal void RequireCommit(HostUpdateSource source, FrozenPayloadApply plan, string? profile, MaintenanceCommitEntry commit)
    {
        if (source.Installation is null)
        {
            if (commit.Intent.Installation is not null) throw Invalid();
            return;
        }
        var original = ReadOriginal(source.Installation, plan.TargetPath, plan.Before, profile);
        var saved = Read<Commit>(commit.Intent.Installation ?? throw Invalid());
        if (saved.OperationId != plan.OperationId || saved.JournalId != plan.JournalId || saved.Host != commit.Host ||
            InstallationIdentityCodec.Unseal(saved.Seal, plan.TargetPath) != Target(original, source)) throw Invalid();
    }

    internal void Publish(HostUpdateSource source, FrozenPayloadApply plan, string profile, MaintenanceCommitEntry commit)
    {
        RequireCommit(source, plan, profile, commit);
        var root = plan.TargetPath;
        var paths = RegisteredPaths(root);
        if (source.Installation is null)
        {
            if (paths is not null) throw Invalid();
            return;
        }
        if (paths is null) throw Invalid();
        RequireAvailable(paths, root);
        var original = ReadOriginal(source.Installation, root, plan.Before, profile);
        Anchor(paths).PublishUpdate(paths, original, Target(original, source));
    }

    private void RequireOriginalIdentity(InstallationIdentity original, string root, ArchivedFileTree before)
    {
        if (original.State != "active" || original.RuntimeId != instance.InstanceId || original.RootIdentity != before.OriginalIdentity ||
            original.ApplicationRoot != root ||
            before.Snapshot.Entries.SingleOrDefault(entry => entry.RelativePath == ApplicationTree.ManifestPath)?.Sha256 != original.ManifestSha256)
            throw Invalid();
    }

    private T Read<T>(BlobReference reference) where T : class
    {
        if (!StoredPlanFormat.IsReference(reference) || reference.SizeBytes > 131072) throw Invalid();
        using var held = _blobs.OpenVerified(reference);
        var bytes = new byte[checked((int)held.Length)];
        held.ReadExactly(bytes);
        using var document = StrictJson.Parse(bytes);
        return document.Deserialize<T>(RuntimeDocumentFile.Json) ?? throw Invalid();
    }

    private static InstallerPaths? RegisteredPaths(string root)
    {
#if NEXUS_TEST_HOST
        var paths = InstallerTestPaths.TryCurrent();
#else
        var paths = InstallerPaths.Current();
#endif
        if (paths is null) return null;
        using var key = Registry.CurrentUser.OpenSubKey(paths.RegistryKey, writable: false);
        return StringComparer.OrdinalIgnoreCase.Equals(key?.GetValue("ApplicationRoot") as string, root) ? paths : null;
    }

    private static void RequireAvailable(InstallerPaths paths, string root)
    {
        if (File.Exists(InstallerExchange.Marker(root)) || Directory.Exists(InstallerExchange.Marker(root)))
            throw Invalid();
        new InstallerRetainedRuntime(paths).RequireManager();
    }

    private static InstallationAnchor Anchor(InstallerPaths paths) => new(paths.ManagerRoot, paths.RegistryKey);
    private static InstallationIdentity Target(InstallationIdentity original, HostUpdateSource source) =>
        original with { ManifestSha256 = source.PayloadManifest.Sha256, ProductVersion = source.HostVersion };
    private static IOException Invalid() => new("maintenance_installation_unverified");
}
