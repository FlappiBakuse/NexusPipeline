using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Win32;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Installation;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Maintenance;

[SupportedOSPlatform("windows")]
internal static class HostPayloadExchange
{
    private const string Prefix = ".nexus-update-";
    private static readonly string[] Entries = ["resources", "README.md", ApplicationTree.MaintenanceEntry, ApplicationTree.HostEntry];

    internal static StagedHostUpdate Stage(RuntimeInstance instance, string root, ContractReader contracts, string profile,
        HostUpdateRequest request, HostUpdateFeed feed, HostUpdateRelease release, Stream input, CancellationToken cancellation)
    {
        var previous = ManifestDigest(root);
        using var original = InstallationPayload.Open(root, previous, profile, exclusiveRoot: false);
        if (AutomaticUpdatePolicy.CompareVersions(release.HostVersion, original.Manifest.HostVersion) < 0) throw Invalid();
        using var archive = PayloadArchive.Open(input, new(4096, 1073741824), Invalid, PayloadArchiveKind.Application, cancellation, null);
        var manifest = new UpdateManifestCodec(contracts).Read(archive.ReadManifest(cancellation), release, profile);
        var recipe = UpdateRecipe.Read(archive, manifest, contracts);
        var update = new StagedHostUpdate(Guid.NewGuid(), request.Feed, release.HostVersion, request.Timing, request.Window,
            previous, release.PayloadManifestSha256, original.RootIdentity, CaptureInstallation(instance, root, previous));
        var staging = Staging(root, update);
        ExclusiveDirectory.Create(staging);
        try
        {
            recipe.Stage(archive, original.Root, original.Manifest, original.ManifestSha256, feed, manifest, staging, cancellation);
            return update;
        }
        catch
        {
            OwnedDirectoryTree.DeleteDirectory(staging);
            throw;
        }
    }

    internal static void Apply(RuntimeInstance instance, string root, ContractReader contracts, NexusStateDatabase database,
        UpdateFeedVerifier verifier, StagedHostUpdate update)
    {
        RequireRoot(root, instance, update);
        var release = UpdateFeedStore.RequireCurrent(instance, database, contracts, verifier, update.Feed, update.Version);
        if (release.PayloadManifestSha256 != update.Manifest) throw Invalid();
        var staging = Staging(root, update);
        using (InstallationPayload.Open(root, update.PreviousManifest, verifier.PayloadProfile, exclusiveRoot: false)) { }
        using (InstallationPayload.Open(staging, update.Manifest, verifier.PayloadProfile, exclusiveRoot: true)) { }
        if (ReadInstallation(root, update) is { } installation && installation.Anchor.Read(root) != installation.Original) throw Invalid();
        foreach (var entry in new[] { ApplicationTree.HostEntry, ApplicationTree.MaintenanceEntry, ApplicationTree.DesktopEntry, ApplicationTree.LauncherEntry })
            ExclusiveProgramAdmission.RequireStopped(PathGuard.Resolve(root, entry), false);
        var backup = Backup(root, update);
        ExclusiveDirectory.Create(backup);
        foreach (var entry in Entries)
        {
            var target = PathGuard.Resolve(root, entry);
            var candidate = PathGuard.Resolve(staging, entry);
            var original = PathGuard.Resolve(backup, entry);
            if (entry == "resources")
            {
                Directory.Move(target, original);
                Directory.Move(candidate, target);
            }
            else File.Replace(candidate, target, original);
        }
    }

    internal static void Publish(string root, StagedHostUpdate update)
    {
        if (ReadInstallation(root, update) is { } installation)
            installation.Anchor.PublishUpdate(installation.Paths, installation.Original, Target(installation.Original, update));
    }

    internal static void Recover(RuntimeInstance instance, string root, NexusStateDatabase database, InstanceLease lease)
    {
        lease.VerifyHeld(instance);
        var updates = new UpdateOperations(database);
        if (updates.Interrupted() is { } interrupted)
            RollBack(instance, root, updates, interrupted.Id, interrupted.Update);
        foreach (var path in Directory.EnumerateDirectories(root, Prefix + "*"))
        {
            var extension = Path.GetExtension(path);
            if (extension is not (".bak" or ".staging" or ".worker")) continue;
            var name = Path.GetFileNameWithoutExtension(path);
            if (!Guid.TryParseExact(name.AsSpan(Prefix.Length), "N", out var stage)) continue;
            var completed = updates.CompletedStage(stage);
            if (completed is null && extension == ".bak") throw Invalid();
            if (completed is null) continue;
            RequireRoot(root, instance, completed);
            if (extension == ".worker")
            {
                try { OwnedDirectoryTree.DeleteDirectory(path); }
                catch (IOException error) when ((error.HResult & 0xffff) is 32 or 33 or 145)
                {
                    // Windows can delay deletion of a process image after its process exits.
                }
            }
            else Discard(root, completed);
        }
    }

    internal static void RollBack(RuntimeInstance instance, string root, UpdateOperations operations, Guid id, StagedHostUpdate update)
    {
        RequireRoot(root, instance, update);
        var exchanged = Directory.Exists(Backup(root, update));
        AtomicDirectorySwap.RestoreOwned(root, Name(update), Entries);
        if (ReadInstallation(root, update) is { } installation)
            installation.Anchor.PublishUpdate(installation.Paths, Target(installation.Original, update), installation.Original);
        operations.Change(id, update, update with
        {
            State = HostUpdateState.Completed,
            Outcome = exchanged ? HostUpdateOutcome.OriginalRestored : HostUpdateOutcome.NotExecuted
        });
        Discard(root, update);
    }

    internal static void Discard(string root, StagedHostUpdate update) =>
        AtomicDirectorySwap.RecoverOwned(root, Name(update), Entries, published: true);

    internal static bool HostDisplaced(string root, StagedHostUpdate update) =>
        File.Exists(PathGuard.Resolve(Backup(root, update), ApplicationTree.HostEntry));

    internal static string WorkerDirectory(string root, StagedHostUpdate update) => PathGuard.Resolve(root, Name(update) + ".worker");
    internal static string Staging(string root, StagedHostUpdate update) => AtomicDirectorySwap.StagingPath(root, Name(update));
    private static string Backup(string root, StagedHostUpdate update) => AtomicDirectorySwap.BackupPath(root, Name(update));
    private static string Name(StagedHostUpdate update) => Prefix + update.StageId.ToString("N");

    private static void RequireRoot(string root, RuntimeInstance instance, StagedHostUpdate update)
    {
        if (PhysicalObjectIdentity.Read(root) != update.RootIdentity) throw Invalid();
        var runtime = Path.GetRelativePath(root, instance.RuntimeRoot);
        if (runtime == "." || Entries.Contains(runtime.Split(Path.DirectorySeparatorChar)[0], StringComparer.OrdinalIgnoreCase) ||
            runtime.StartsWith(Name(update), StringComparison.OrdinalIgnoreCase)) throw Invalid();
    }

    private static string ManifestDigest(string root)
    {
        using var input = File.OpenRead(PathGuard.Resolve(root, ApplicationTree.ManifestPath));
        if (input.Length is < 1 or > StrictJson.MaximumBytes) throw Invalid();
        return Convert.ToHexStringLower(SHA256.HashData(input));
    }

    private static byte[]? CaptureInstallation(RuntimeInstance instance, string root, string manifest)
    {
        var paths = RegisteredPaths(root);
        if (paths is null) return null;
        if (Path.Exists(InstallerExchange.Marker(root))) throw Invalid();
        new InstallerRetainedRuntime(paths).RequireManager();
        var anchor = new InstallationAnchor(paths.ManagerRoot, paths.RegistryKey);
        var identity = anchor.Read(root) ?? throw Invalid();
        if (identity.RuntimeId != instance.InstanceId || identity.ManifestSha256 != manifest || identity.State != "active") throw Invalid();
        return anchor.ReadSealBytes();
    }

    private static (InstallerPaths Paths, InstallationAnchor Anchor, InstallationIdentity Original)? ReadInstallation(
        string root, StagedHostUpdate update)
    {
        var paths = RegisteredPaths(root);
        if ((paths is null) != (update.Installation is null)) throw Invalid();
        if (paths is null) return null;
        var original = InstallationIdentityCodec.Unseal(update.Installation!, root);
        if (original.ManifestSha256 != update.PreviousManifest || original.RootIdentity != update.RootIdentity) throw Invalid();
        return (paths, new(paths.ManagerRoot, paths.RegistryKey), original);
    }

    private static InstallationIdentity Target(InstallationIdentity original, StagedHostUpdate update) =>
        original with { ManifestSha256 = update.Manifest, ProductVersion = update.Version };

    private static InstallerPaths? RegisteredPaths(string root)
    {
#if NEXUS_TEST_HOST
        var paths = InstallerTestPaths.TryCurrent();
#else
        var paths = InstallerPaths.Current();
#endif
        if (paths is null) return null;
        using var key = Registry.CurrentUser.OpenSubKey(paths.RegistryKey, writable: false);
        return string.Equals(key?.GetValue("ApplicationRoot") as string, root, StringComparison.OrdinalIgnoreCase) ? paths : null;
    }

    private static IOException Invalid() => new("maintenance_payload_unbound");
}
