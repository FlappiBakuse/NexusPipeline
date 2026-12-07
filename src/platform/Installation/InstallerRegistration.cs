using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage.Recovery;

namespace NexusPipeline.Platform.Installation;

[SupportedOSPlatform("windows")]
internal sealed class InstallerRegistration(InstallerPaths paths, string profile, string workerPath)
{
    private static readonly byte[] Entropy = "nexus.installer.registration/v1"u8.ToArray();
    private InstallerExchange Exchange => new(paths, profile);
    private InstallationAnchor Anchor => new(paths.ManagerRoot, paths.RegistryKey);
    private sealed record Plan(Guid Id, ProcessIdentity Setup, PhysicalObjectIdentity Root, string Manifest, string Worker,
        InstallationIdentity? Original, Guid? RuntimeId);

    internal static string Marker(string root) => PathGuard.Resolve(root, ".nexus-install-register.protected");

    internal void RecoverTransition(string root, ProcessIdentity setup, string workRoot)
    {
        Exchange.Recover(root, setup, RequireWorker(), workRoot);
        if (!File.Exists(Marker(root))) return;
        using var gate = InstallerRuntimeGate.Acquire(root);
        var plan = Read(root);
        if (WriterStopEvidence.ObserveProcess(plan.Setup) != WriterState.Stopped)
            throw InstallationIdentityCodec.Invalid();
        if (Anchor.ReadSealIfPresent(root) is { State: "active" } current && current.ManifestSha256 == plan.Manifest &&
            current.RuntimeId == plan.RuntimeId && current.InstallationId == (plan.Original?.InstallationId ?? plan.Id) &&
            current.Worker.Sha256 == plan.Worker)
        {
            Anchor.PublishRegistration(current);
            File.Delete(Marker(root));
            return;
        }
        Cancel(root, plan);
    }

    internal InstallerExchangePlan BeginTransition(string root, Guid transactionId, InstallerTargetManifest target,
        ProcessIdentity setup, string workRoot) =>
        Exchange.Begin(root, transactionId, target, setup, RequireWorker(), workRoot);

    internal void CancelTransition(string root, Guid transactionId, string workRoot) =>
        Exchange.Cancel(root, transactionId, RequireWorker(), workRoot);

    internal void PreserveTransition(string root, Guid transactionId) =>
        Exchange.RequireCurrent(root, transactionId, RequireWorker());

    internal void ApplyTransition(string root, Guid transactionId, string payloadRoot, string workRoot) =>
        Exchange.Apply(root, transactionId, RequireWorker(), payloadRoot, workRoot);

    internal void Begin(string root, Guid transactionId, InstallerTargetManifest target, ProcessIdentity setup, string? workRoot)
    {
        InstallerRuntimeGate.RequireCaller(setup);
        if (transactionId == Guid.Empty || target.Profile != profile) throw InstallationIdentityCodec.Invalid();
        var worker = RequireWorker();
        if (File.Exists(Marker(root)))
        {
            var existing = Read(root);
            if (existing.Id != transactionId || existing.Setup != setup || existing.Manifest != target.Sha256 || existing.Worker != worker)
                throw InstallationIdentityCodec.Invalid();
            return;
        }
        var destination = InstallationDestination.Inspect(root, paths);
        var original = destination.Identity;
        using var native = Registry.CurrentUser.OpenSubKey(paths.UninstallRegistryKey);
        if (destination.Kind == InstallationDestinationKind.Owned || native is not null) throw InstallationIdentityCodec.Invalid();
        if (original is not null)
            new InstallerRetainedRuntime(paths).Admit(original, setup, workRoot);
        Directory.CreateDirectory(destination.Root);
        Write(destination.Root, new(transactionId, setup, PhysicalObjectIdentity.Read(destination.Root), target.Sha256, worker, original, null));
    }

    internal InstallationIdentity Register(string root, Guid transactionId, string? initialExtensions)
    {
        var worker = RequireWorker();
        if (!File.Exists(Marker(root)))
        {
            var current = Anchor.Read(root);
            if (transactionId == Guid.Empty || current is not { State: "active" } || current.Worker.Sha256 != worker)
                throw InstallationIdentityCodec.Invalid();
            using var ready = InstallationPayload.Open(root, current.ManifestSha256, profile, exclusiveRoot: false);
            using var native = InstallationAnchor.OpenNative(paths, root, current.ProductVersion, current.ProductVersion, writable: false);
            return current;
        }

        var plan = RequireCurrent(root, transactionId);
        if (plan.Worker != worker) throw InstallationIdentityCodec.Invalid();
        using var payload = InstallationPayload.Open(root, plan.Manifest, profile, exclusiveRoot: false);
        using var registration = InstallationAnchor.OpenNative(paths, root, payload.Manifest.HostVersion, payload.Manifest.HostVersion, writable: false);
        paths.RequireShortcuts(root);
        var retained = new InstallerRetainedRuntime(paths);
        retained.RequireManager();
        if (plan.Original is { } saved && plan.RuntimeId is null && Anchor.Read(root, retainedEngineReplaced: true) != saved)
            throw InstallationIdentityCodec.Invalid();
        var instanceRoot = new InstanceRoot(new());
        var runtimeRoot = PathGuard.Resolve(root, "runtime");
        RuntimeInstance runtime;
        if (plan.Original is { } original)
            runtime = retained.RequireRuntime(original);
        else if (plan.RuntimeId is { } recovered)
        {
            runtime = instanceRoot.OpenExisting(runtimeRoot);
            if (runtime.InstanceId != recovered) throw InstallationIdentityCodec.Invalid();
        }
        else
        {
            if (File.Exists(runtimeRoot) || Directory.Exists(runtimeRoot)) throw InstallationIdentityCodec.Invalid();
            runtime = instanceRoot.OpenInstaller(runtimeRoot, plan.Setup);
        }
        using var lease = InstanceLease.AcquireInstaller(runtime, new(), plan.Setup);
        if (plan.RuntimeId is null) Write(root, plan with { RuntimeId = runtime.InstanceId });

        var database = RuntimeStorage.Initialize(runtime, lease);
        if (plan.Original is null && initialExtensions is not null)
            InstallerInitialExtensions.InstallAsync(runtime, lease, database, root, initialExtensions).GetAwaiter().GetResult();
        else if (plan.Original is null || database.Recovery.Reason is not null)
            _ = RuntimeOperationRecovery.Recover(runtime, new(), database, lease,
                new(root, Path.Combine(runtime.RuntimeRoot, "extensions")));

        var engine = InstallationAnchor.ReadFile(PathGuard.Resolve(root, InstallationAnchor.EngineEntry));
        var installedWorker = PublishWorker(worker);
        var identity = new InstallationIdentity("nexus.installation", 1, "v1", plan.Original?.InstallationId ?? transactionId,
            InstallationIdentityCodec.UserSid, root, plan.Root, runtime.InstanceId, PhysicalObjectIdentity.Read(runtimeRoot), plan.Manifest,
            payload.Manifest.HostVersion, "active", plan.Original?.CreatedAt ?? DateTimeOffset.UtcNow, installedWorker, engine);
        Anchor.PublishRegistration(identity);
        File.Delete(Marker(root));
        return identity;
    }

    internal void CancelPrepared(string root, Guid transactionId) => Cancel(root, RequireCurrent(root, transactionId));

    private void Cancel(string root, Plan plan)
    {
        using var native = Registry.CurrentUser.OpenSubKey(paths.UninstallRegistryKey);
        if (native is not null || plan.RuntimeId is not null ||
            Directory.EnumerateFileSystemEntries(root).Any(path => !StringComparer.OrdinalIgnoreCase.Equals(path, Marker(root)) &&
                !(plan.Original is not null && StringComparer.OrdinalIgnoreCase.Equals(path, Path.Combine(root, "runtime")))))
            throw InstallationIdentityCodec.Invalid();
        File.Delete(Marker(root));
    }

    private Plan RequireCurrent(string root, Guid transaction)
    {
        var plan = Read(root);
        InstallerRuntimeGate.RequireCaller(plan.Setup);
        if (plan.Id != transaction) throw InstallationIdentityCodec.Invalid();
        return plan;
    }

    private static Plan Read(string root)
    {
        var bytes = File.ReadAllBytes(Marker(root));
        if (bytes.Length is < 1 or > 65536) throw InstallationIdentityCodec.Invalid();
        var decoded = WindowsDataProtection.Transform(bytes, Entropy, protect: false, maximumOutputBytes: 65536);
        var plan = JsonSerializer.Deserialize<Plan>(decoded, RuntimeDocumentFile.Json) ?? throw InstallationIdentityCodec.Invalid();
        if (plan.Id == Guid.Empty || plan.Root != PhysicalObjectIdentity.Read(root)) throw InstallationIdentityCodec.Invalid();
        return plan;
    }

    private static void Write(string root, Plan plan) => AtomicFile.Write(root, Marker(root),
        WindowsDataProtection.Transform(RuntimeDocumentFile.Encode(plan), Entropy, protect: true, maximumOutputBytes: 65536));

    private InstallerFile PublishWorker(string expected)
    {
        var manager = PathGuard.Resolve(paths.ManagerRoot, paths.ManagerRoot);
        Directory.CreateDirectory(manager);
        var installed = PathGuard.Resolve(manager, InstallationAnchor.WorkerFile);
        if (File.Exists(installed) && InstallationAnchor.ReadFile(installed) is { } current && current.Sha256 == expected) return current;
        var staging = PathGuard.Resolve(manager, InstallationAnchor.WorkerFile + ".staging");
        File.Copy(workerPath, staging, overwrite: true);
        var copied = InstallationAnchor.ReadFile(staging);
        if (copied.Sha256 != expected) throw InstallationIdentityCodec.Invalid();
        File.Move(staging, installed, overwrite: true);
        return copied;
    }

    private string RequireWorker()
    {
        var path = PhysicalPathPolicy.NormalizeWithoutLinks(workerPath);
        PhysicalObjectIdentity.RequireSingleLink(path);
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        UpdateBuildProfile.RequireBundle(source, "NexusPipeline.Installer.dll", profile);
        source.Position = 0;
        return Convert.ToHexStringLower(SHA256.HashData(source));
    }
}

[SupportedOSPlatform("windows")]
internal static class InstallerInitialExtensions
{
    internal static async Task InstallAsync(RuntimeInstance instance, InstanceLease lease, NexusStateDatabase database,
        string application, string source)
    {
        var contracts = new ContractReader();
        var roots = new PayloadApplyRoots(application, Path.Combine(instance.RuntimeRoot, "extensions"));
        Directory.CreateDirectory(roots.ExtensionPayloadRoot);
        var recovery = RuntimeOperationRecovery.Recover(instance, contracts, database, lease, roots);
        var resources = new ResourceLeaseManager(new HostLifecycle(recovery, TimeProvider.System));
        await using var runtime = new ExtensionRuntimeLifecycle(instance, database, lease, contracts, roots, resources,
            recovery, new ExecutionProviderRegistry(), ExtensionReleaseTrust.Configured());
        await new InitialExtensionInstaller(instance, database, lease, contracts, roots, resources, recovery, runtime)
            .InitializeAsync(source, CancellationToken.None).ConfigureAwait(false);
    }
}
