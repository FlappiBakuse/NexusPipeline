using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Installation;

internal sealed record InstallerExchangePlan(Guid TransactionId, ProcessIdentity SetupOwner, string WorkerSha256,
    InstallationIdentity Original, string ManifestSha256, string ProductVersion, bool Published = false);

[SupportedOSPlatform("windows")]
internal sealed class InstallerExchange(InstallerPaths paths, string profile)
{
    private const string Payload = ".nexus-install-payload";
    private static ReadOnlySpan<byte> Entropy => "nexus.installer.exchange/v1"u8;
    private InstallationAnchor Anchor => new(paths.ManagerRoot, paths.RegistryKey);

    internal static string Marker(string root) => PathGuard.Resolve(root, ".nexus-install-transition.protected");

    internal InstallerExchangePlan Begin(string root, Guid transaction, InstallerTargetManifest target, ProcessIdentity setup,
        string worker, string workRoot)
    {
        if (target.Profile != profile || transaction == Guid.Empty) throw InstallationIdentityCodec.Invalid();
        return new InstallerOwnedRuntime(paths, profile).Use(root, setup, workRoot, source =>
        {
            var plan = new InstallerExchangePlan(transaction, setup, worker, source.Identity, target.Sha256, target.ProductVersion);
            if (File.Exists(Marker(root)))
            {
                if (Read(root) != plan) throw InstallationIdentityCodec.Invalid();
                return plan;
            }
            RequireUnused(root);
            Write(root, plan);
            return plan;
        });
    }

    internal InstallerExchangePlan RequireCurrent(string root, Guid transaction, string worker)
    {
        InstallerRuntimeGate.RequireHeld(root);
        var plan = Read(root);
        InstallerRuntimeGate.RequireCaller(plan.SetupOwner);
        if (plan.TransactionId != transaction || plan.WorkerSha256 != worker) throw InstallationIdentityCodec.Invalid();
        return plan;
    }

    internal void Apply(string root, Guid transaction, string worker, string source, string workRoot)
    {
        var plan = RequireCurrent(root, transaction, worker);
        var owned = new InstallerOwnedRuntime(paths, profile);
        owned.RequireExternalRoot(root, source, workRoot);
        owned.RequireExternalRoot(root, workRoot, paths.ManagerRoot);
        var original = Anchor.Read(root) ?? throw InstallationIdentityCodec.Invalid();
        if (original != plan.Original) throw InstallationIdentityCodec.Invalid();
        RequireStopped(root);

        var runtime = new InstallerRetainedRuntime(paths).RequireRuntime(original);
        using var lease = InstanceLease.AcquireInstaller(runtime, new(), plan.SetupOwner);
        _ = new InstallerRuntimeAdmission(runtime).Open(lease, workRoot, null);
        using (InstallationPayload.Open(root, original.ManifestSha256, profile, exclusiveRoot: false)) { }
        RequireUnused(root);
        var staging = AtomicDirectorySwap.StagingPath(root, Payload);
        try
        {
            using (var input = InstallationPayload.Open(source, plan.ManifestSha256, profile, exclusiveRoot: true))
            {
                ExclusiveDirectory.Create(staging);
                foreach (var item in input.Snapshot.Entries.Skip(1))
                {
                    var destination = PathGuard.Resolve(staging, item.RelativePath);
                    if (item.Kind == FileObjectKind.Directory) Directory.CreateDirectory(destination);
                    else File.Copy(PathGuard.Resolve(input.Root, item.RelativePath), destination);
                }
            }
            using (InstallationPayload.Open(staging, plan.ManifestSha256, profile, exclusiveRoot: true)) { }
            AtomicDirectorySwap.SwapOwned(root, Payload, ApplicationTree.Roots, () =>
            {
                using var installed = InstallationPayload.Open(root, plan.ManifestSha256, profile, exclusiveRoot: false);
                if (installed.Manifest.HostVersion != plan.ProductVersion) throw InstallationIdentityCodec.Invalid();
                Anchor.PublishUpdate(paths, plan.Original, Target(plan));
                Write(root, plan with { Published = true });
            });
            File.Delete(Marker(root));
        }
        catch
        {
            Reconcile(root, Read(root));
            throw;
        }
    }

    internal void Cancel(string root, Guid transaction, string worker, string workRoot)
    {
        var plan = RequireCurrent(root, transaction, worker);
        RecoverUnderGuard(root, plan, plan.SetupOwner, workRoot);
    }

    internal void Recover(string root, ProcessIdentity setup, string worker, string workRoot)
    {
        InstallerRuntimeGate.RequireCaller(setup);
        using var gate = InstallerRuntimeGate.Acquire(root);
        if (!File.Exists(Marker(root))) return;
        var plan = Read(root);
        if (plan.WorkerSha256 != worker || WriterStopEvidence.ObserveProcess(plan.SetupOwner) != WriterState.Stopped)
            throw InstallationIdentityCodec.Invalid();
        RecoverUnderGuard(root, plan, setup, workRoot);
    }

    private void RecoverUnderGuard(string root, InstallerExchangePlan plan, ProcessIdentity setup, string workRoot)
    {
        new InstallerOwnedRuntime(paths, profile).RequireExternalRoot(root, workRoot, null);
        RequireStopped(root);
        var runtime = new InstallerRetainedRuntime(paths).RequireRuntime(plan.Original);
        using var lease = InstanceLease.AcquireInstaller(runtime, new(), setup);
        _ = new InstallerRuntimeAdmission(runtime).Open(lease, workRoot, null);
        Reconcile(root, plan);
    }

    private void Reconcile(string root, InstallerExchangePlan plan)
    {
        var current = Anchor.ReadSeal(root);
        var target = Target(plan);
        if (current != target && current != plan.Original) throw InstallationIdentityCodec.Invalid();
        var expected = plan.Published ? target : plan.Original;
        AtomicDirectorySwap.RecoverOwned(root, Payload, ApplicationTree.Roots, plan.Published);
        using var restored = InstallationPayload.Open(root, expected.ManifestSha256, profile, exclusiveRoot: false);
        Anchor.PublishUpdate(paths, plan.Published ? plan.Original : target, expected);
        File.Delete(Marker(root));
    }

    private InstallerExchangePlan Read(string root)
    {
        var bytes = File.ReadAllBytes(Marker(root));
        if (bytes.Length is < 1 or > 65536) throw InstallationIdentityCodec.Invalid();
        var json = WindowsDataProtection.Transform(bytes, Entropy.ToArray(), protect: false, maximumOutputBytes: 65536);
        var plan = JsonSerializer.Deserialize<InstallerExchangePlan>(json, RuntimeDocumentFile.Json) ?? throw InstallationIdentityCodec.Invalid();
        InstallationIdentityCodec.Validate(plan.Original);
        if (!StringComparer.OrdinalIgnoreCase.Equals(root, plan.Original.ApplicationRoot) ||
            PhysicalObjectIdentity.Read(root) != plan.Original.RootIdentity)
            throw InstallationIdentityCodec.Invalid();
        return plan;
    }

    private static void Write(string root, InstallerExchangePlan plan)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(plan, RuntimeDocumentFile.Json);
        AtomicFile.Write(root, Marker(root), WindowsDataProtection.Transform(bytes, Entropy.ToArray(), protect: true, maximumOutputBytes: 65536));
    }

    private static InstallationIdentity Target(InstallerExchangePlan plan) =>
        plan.Original with { ManifestSha256 = plan.ManifestSha256, ProductVersion = plan.ProductVersion };

    private static void RequireStopped(string root)
    {
        foreach (var entry in new[] { ApplicationTree.HostEntry, ApplicationTree.LauncherEntry, ApplicationTree.MaintenanceEntry, ApplicationTree.DesktopEntry })
        {
            var path = PathGuard.Resolve(root, entry);
            if (File.Exists(path)) ExclusiveProgramAdmission.RequireStopped(path, false);
        }
    }

    private static void RequireUnused(string root)
    {
        foreach (var name in new[] { Payload + ".staging", Payload + ".bak" })
        {
            var path = PathGuard.Resolve(root, name);
            if (File.Exists(path) || Directory.Exists(path)) throw InstallationIdentityCodec.Invalid();
        }
    }
}
