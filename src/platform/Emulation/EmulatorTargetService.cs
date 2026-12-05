using System.Runtime.Versioning;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Emulation;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Serialization.Protocol;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Networking;
using NexusPipeline.Platform.Processes;
using System.Diagnostics;
using System.Security.Principal;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Emulation;

internal sealed record EmulatorTargetOption(EmulatorTargetSelection Selection, string Name, string Endpoint, AutomationPath Adb);
internal sealed record EmulatorDiscoveryView(string State, long CatalogRevision, IReadOnlyList<EmulatorRoot> Roots,
    IReadOnlyList<EmulatorTargetOption> Targets, IReadOnlyList<EmulatorDiagnostic> Diagnostics);
internal sealed record EmulatorPlanSource(EmulatorTargetFrozen Target, ExecutionPlanExtensionLocksItem Lock);

[SupportedOSPlatform("windows")]
internal sealed class EmulatorTargetService(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
    InstanceLease lease, ResourceLeaseManager resources, PayloadApplyRoots payloadRoots, ExtensionActivator activator,
    Func<IEnumerable<string>>? registry, string? sharedDataRoot, Func<BlueStacksDesktopInstallation?>? desktopReader) : IDisposable
{
    private sealed record DiscoveryRoots(IReadOnlyList<EmulatorRoot> Roots, BlueStacksDesktopInstallation? Desktop);
    internal sealed record RuntimeEndpoint(string InstallationRoot, int? ProcessId, IReadOnlyList<string> Workers);
    private readonly EmulatorInstalledReader _installed = new(instance, database, contracts, payloadRoots, activator);
    private readonly BlueStacksAdbServer _blueStacksAdb = new();

    internal void RequireAndroid(AutomationScript script) => _installed.RequireAndroid(script);

    internal async ValueTask<EmulatorDiscoveryView> DiscoverAsync(Guid scriptId, long revision, IReadOnlyList<Guid> rootIds,
        Action authorize, CancellationToken cancellation)
    {
        var catalog = ReadCatalog(revision); var script = catalog.Scripts.SingleOrDefault(value => value.Id == scriptId)
            ?? throw new IOException("emulator_script_missing");
        _installed.RequireAndroid(script);
        var selected = rootIds.Select(id => catalog.Roots.SingleOrDefault(value => value.Id == id)
            ?? throw new IOException("emulator_root_missing")).ToArray();
        var providers = activator.Emulators.List();
        if (providers.Count == 0) throw new IOException("emulator_provider_unavailable");
        var views = new List<EmulatorDiscoveryView>();
        foreach (var owner in providers)
        {
            var roots = ReadRoots(selected, owner, null);
            views.Add(await UseAsync(roots, authorize, (provider, inventory, discovery, current, installed) =>
            {
            var targets = new List<EmulatorTargetOption>(); var diagnostics = discovery.Diagnostics.ToList();
            foreach (var (source, candidate) in discovery.Sources.SelectMany(source =>
                source.Enumeration.Instances.Select(candidate => (source, candidate))))
                {
                    if (candidate.CandidatePorts.Count == 0) diagnostics.Add(new(source.Installation.Vendor, source.Installation.Id, "emulator_endpoint_unavailable"));
                    foreach (var port in candidate.CandidatePorts.Distinct().Order())
                    {
                        try
                        {
                            var target = provider.Select(discovery.Sources, candidate.TargetId ?? throw new IOException("emulator_target_missing"), "127.0.0.1:" + port, true);
                            var root = RootFor(roots.Roots, target.Installation.Adb?.Path ?? throw new IOException("emulator_bundled_adb_required"));
                            var directory = inventory.InstanceDirectory(target, provider.Describe(target));
                            _ = BlueStacksDesktopAttachment.Read(target);
                            targets.Add(new(Selection(target, root.Id, directory, owner), candidate.DisplayName, target.Endpoint,
                                new(root.Id, Path.GetRelativePath(root.Path, target.Installation.Adb!.Path).Replace('\\', '/'))));
                        }
                        catch (Exception error) when (error is EmulatorException or IOException or ArgumentException)
                        {
                            var code = "emulator_target_unavailable";
                            if (error is EmulatorException refused) code = refused.Code;
                            else if (error.Message.StartsWith("emulator_", StringComparison.Ordinal) &&
                                error.Message.All(value => char.IsAsciiLetterOrDigit(value) || value == '_')) code = error.Message;
                            diagnostics.Add(new(source.Installation.Vendor, source.Installation.Id, code));
                        }
                    }
                }
            current(); _ = ReadCatalog(revision);
            return ValueTask.FromResult(new EmulatorDiscoveryView(discovery.State, revision, roots.Roots, targets, diagnostics.Distinct().ToArray()));
            }, cancellation, owner, null).ConfigureAwait(false));
        }
        return new(views.All(view => view.State == "ready") ? "ready" : "partial", revision,
            views.SelectMany(view => view.Roots).DistinctBy(root => root.Id).ToArray(),
            views.SelectMany(view => view.Targets).ToArray(), views.SelectMany(view => view.Diagnostics).ToArray());
    }

    internal EmulatorPlanSource Capture(AutomationScript script, IReadOnlyList<AutomationRoot> roots)
    {
        _installed.RequireAndroid(script);
        var android = script.Target?.Android ?? throw new IOException("emulator_android_required");
        var expected = android.Emulator ?? throw new IOException("emulator_selection_required");
        var root = roots.Single(value => value.Id == expected.RootId);
        var declared = new EmulatorRoot(root.Id, root.Name, root.Path, true);
        var owner = activator.Emulators.Select(expected.ExtensionId, expected.ProviderId);
        var all = ReadRoots([root], owner, null);
        return UseAsync(all, () => lease.VerifyHeld(instance), (provider, inventory, discovery, current, installed) =>
        {
            var target = provider.Select(discovery.Sources, expected.TargetId, ExecutionAndroidCommands.Endpoint(android.Endpoint), true);
            var description = provider.Describe(target);
            var directory = inventory.InstanceDirectory(target, description); var selection = Selection(target, declared.Id, directory, owner);
            if (selection.Vendor != expected.Vendor || selection.RootId != expected.RootId.ToString("D") || selection.Generation != expected.Generation ||
                target.Installation.Adb is null || PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(root.Path, android.Tool.RelativePath)) != target.Installation.Adb.Path)
                throw new IOException("emulator_selection_changed");
            current();
            var blobs = new RuntimePayloadStore(instance, contracts); var manifest = installed.PersistManifest(blobs);
            var identity = PhysicalObjectIdentity.Read(directory);
            var extensionLock = new ExecutionPlanExtensionLocksItem { ExtensionId = installed.Installed.ExtensionId, PackageVersion = installed.Installed.Package.PackageVersion,
                SdkVersion = installed.SdkVersion, ContractFingerprint = installed.ContractFingerprint,
                ManifestSha256 = manifest.Sha256, PackageSha256 = installed.Installed.Package.ArchiveSha256 };
            var observations = inventory.ReadEvidence().SelectMany(value => new[] { blobs.PersistContent(value.StandardOutput, default),
                blobs.PersistContent(value.StandardError, default) }).Distinct().ToArray();
            var adb = ExecutionHookImages.Capture(target.Installation.Adb.Path, true, null);
            var attached = BlueStacksDesktopAttachment.Read(target);
            var transport = attached is null ? null : _blueStacksAdb.Reserve(adb, instance.InstanceId);
            var proof = new EmulatorSourceProof(EmulatorTargetProof.Format, EmulatorTargetProof.Version, selection, target.Installation.Id,
                target.Instance.Identity, target.Instance.ControlName, target.Instance.Index, directory,
                new() { VolumeSerial = identity.VolumeSerial, FileId = identity.FileId },
                ExecutionHookImages.Capture(target.Installation.Control.Path, true, null), adb, target.Endpoint,
                new() { RelativePath = manifest.RelativePath, SizeBytes = manifest.SizeBytes, Sha256 = manifest.Sha256 }, extensionLock,
                installed.Activation.ToString("D"), installed.Installed.Revision, observations)
                { ProviderId = owner.ProviderId,
                    Launch = description.Launch is { } launch ? EmulatorTargetProof.Command(launch, target) : null,
                    Quit = description.Quit is { } quit ? EmulatorTargetProof.Command(quit, target) : null,
                    AttachedPlayer = attached, AdbTransport = transport };
            current();
            return ValueTask.FromResult(new EmulatorPlanSource(EmulatorTargetProof.Freeze(proof, blobs), extensionLock));
        }, default, owner, null).AsTask().GetAwaiter().GetResult();
    }

    internal void RequireCurrent(EmulatorTargetFrozen target, AutomationScript script)
    {
        lease.VerifyHeld(instance); _installed.RequireAndroid(script);
        using var installed = _installed.Open(target.ExtensionId, "emulator.provide");
        if (installed.Installed.Revision != target.InstalledRevision || installed.Installed.Package.ArchiveSha256 != target.PackageSha256 ||
            installed.Activation.ToString("D") != target.ActivationId) throw new IOException("emulator_activation_changed");
        EmulatorTargetProof.RequireCurrent(target);
    }

    internal void RequireRuntime(ExecutionTargetAndroid android, Guid scriptId) => RequireRuntimeAsync(android, scriptId, default, false).AsTask().GetAwaiter().GetResult();

    internal async ValueTask RequireRuntimeAsync(ExecutionTargetAndroid android, Guid scriptId, CancellationToken cancellation, bool waitForRunning)
    {
        cancellation.ThrowIfCancellationRequested();
        var frozen = android.Emulator ?? throw new IOException("emulator_selection_required");
        var catalog = new AutomationDefinitionStore(database).Read();
        var script = catalog.Scripts.SingleOrDefault(value => value.Id == scriptId) ?? throw new IOException("emulator_script_missing");
        RequireCurrent(frozen, script);
        var proof = EmulatorTargetProof.Read(frozen, android, new RuntimePayloadStore(instance, contracts));
        var root = catalog.Roots.SingleOrDefault(value => value.Id.ToString("D") == frozen.Selection.RootId) ?? throw new IOException("emulator_root_missing");
        var owner = activator.Emulators.Select(frozen.ExtensionId, frozen.ProviderId);
        var roots = ReadRoots([root], owner, frozen.Selection.Vendor);
        ValueTask<RuntimeEndpoint> Resolve() =>
            UseAsync(roots, () => lease.VerifyHeld(instance),
            (provider, inventory, found, current, installed) =>
        {
            var target = provider.Select(found.Sources, frozen.Selection.TargetId, android.Endpoint, true);
            var description = provider.Describe(target);
            var directory = inventory.InstanceDirectory(target, description);
            var actual = Selection(target, root.Id, directory, owner);
            if (actual != frozen.Selection || target.Installation.Id != frozen.InstallationId ||
                target.Installation.Adb?.Path != android.Tool.Path || target.Installation.Adb.Sha256 != android.Tool.Sha256 ||
                target.Installation.Control.Path != frozen.Control.Path || target.Installation.Control.Sha256 != frozen.Control.Sha256)
                throw new IOException("emulator_mapping_changed");
            if (!EmulatorTargetProof.SameCommand(frozen.Launch, description.Launch is { } launch ? EmulatorTargetProof.Command(launch, target) : null) ||
                !EmulatorTargetProof.SameCommand(frozen.Quit, description.Quit is { } quit ? EmulatorTargetProof.Command(quit, target) : null))
                throw new IOException("emulator_command_changed");
            var player = BlueStacksDesktopAttachment.Read(target);
            if (proof.AttachedPlayer != player) throw new IOException("emulator_desktop_listener_changed");
            if (proof.AdbTransport is { } transport)
            {
                _blueStacksAdb.Attach(transport, android.Tool, target.Endpoint, player!, cancellation);
                if (player != BlueStacksDesktopAttachment.Read(target)) throw new IOException("emulator_desktop_listener_changed");
            }
            var workers = provider.Layouts.Single(layout => StringComparer.OrdinalIgnoreCase.Equals(layout.Vendor, target.Installation.Vendor)).WorkerNames;
            current();
            return ValueTask.FromResult(new RuntimeEndpoint(target.Installation.RootPath, target.Instance.ProcessId, workers.ToArray()));
        }, cancellation, owner, frozen.Selection.Vendor);
        var admission = await Resolve().ConfigureAwait(false);
        if (!waitForRunning) return;

        var endpoint = ExecutionAndroidCommands.Endpoint(android.Endpoint);
        var port = int.Parse(endpoint.AsSpan(endpoint.LastIndexOf(':') + 1), System.Globalization.CultureInfo.InvariantCulture);
        await WaitForEndpointAsync(port, frozen.InstanceDirectory, admission, Resolve,
            () => RequireCurrent(frozen, script), TimeProvider.System, cancellation).ConfigureAwait(false);
    }

    internal static async ValueTask WaitForEndpointAsync(int port, string directory, RuntimeEndpoint admission,
        Func<ValueTask<RuntimeEndpoint>> resolve, Action requireCurrent, TimeProvider clock, CancellationToken cancellation)
    {
        var installRoot = admission.InstallationRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var sourceIdentity = PhysicalObjectIdentity.Read(directory);
        using var self = Process.GetCurrentProcess();
        using var user = WindowsIdentity.GetCurrent();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            if (PhysicalObjectIdentity.Read(directory) != sourceIdentity)
                throw new IOException("emulator_instance_generation_changed");
            var listener = LoopbackTcpPeer.ObserveListener(port);
            if (listener is { Status: TcpOwnerStatus.Matched, ProcessId: { } pid } && OwnsProcess(pid))
            {
                if (admission.ProcessId != pid)
                {
                    var current = await resolve().ConfigureAwait(false);
                    if (!StringComparer.OrdinalIgnoreCase.Equals(current.InstallationRoot, admission.InstallationRoot))
                        throw new IOException("emulator_mapping_changed");
                    admission = current;
                }
                if (admission.ProcessId is > 0 and int mapped && OwnsProcess(mapped) &&
                    (mapped == pid || OwnsProcess(pid)) && LoopbackTcpPeer.ObserveListener(port) == listener)
                {
                    cancellation.ThrowIfCancellationRequested();
                    if (PhysicalObjectIdentity.Read(directory) != sourceIdentity)
                        throw new IOException("emulator_instance_generation_changed");
                    requireCurrent();
                    return;
                }
            }
            // lint-allow: PERF_NO_BUSY_POLLING - Probe the single bound emulator port once per second until the launch deadline cancels.
            await Task.Delay(TimeSpan.FromSeconds(1), clock, cancellation).ConfigureAwait(false);
        }

        bool OwnsProcess(int pid)
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                using var handle = JobNative.OpenProcess(0x101000, false, pid);
                if (handle.IsInvalid) return false;
                var identity = ProcessIdentityReader.ReadMetadata(handle, pid);
                var image = PhysicalPathPolicy.NormalizeWithoutLinks(identity.ImagePath);
                return identity.UserSid == user.User?.Value && process.SessionId == self.SessionId &&
                    image.StartsWith(installRoot, StringComparison.OrdinalIgnoreCase) &&
                    (pid == admission.ProcessId ||
                     admission.Workers.Contains(Path.GetFileName(image), StringComparer.OrdinalIgnoreCase) ||
                     admission.Workers.Contains(Path.GetFileNameWithoutExtension(image), StringComparer.OrdinalIgnoreCase)) &&
                    process.StartTime.ToUniversalTime() == identity.CreatedAtUtc && JobNative.WaitForSingleObject(handle, 0) == 258;
            }
            catch (Exception error) when (error is IOException or ArgumentException or InvalidOperationException or
                System.ComponentModel.Win32Exception or UnauthorizedAccessException) { return false; }
        }
    }

    internal void RequireActivation(EmulatorTargetFrozen target, Guid scriptId)
    {
        var script = new AutomationDefinitionStore(database).Read().Scripts.SingleOrDefault(value => value.Id == scriptId)
            ?? throw new IOException("emulator_script_missing");
        RequireCurrent(target, script);
    }

    private async ValueTask<T> UseAsync<T>(DiscoveryRoots roots, Action authorize,
        Func<IEmulatorProvider, EmulatorInventoryScope, EmulatorDiscoveryResult, Action, EmulatorInstalledSource, ValueTask<T>> callback,
        CancellationToken cancellation, (string ExtensionId, string ProviderId) selected, string? vendor)
    {
        using var installed = _installed.Open(selected.ExtensionId, "emulator.provide");
        return await activator.Emulators.UseAsync(selected.ExtensionId, selected.ProviderId, async (provider, active) =>
        {
            void Current() { authorize(); lease.VerifyHeld(instance); active(); _installed.Require(installed); }
            Current();
            await using var inventory = EmulatorInventoryScope.Prepare(instance, lease, resources,
                roots.Roots.Select(value => value.Path).ToArray(), Current, TimeSpan.FromMinutes(1), roots.Desktop, vendor);
            var found = await provider.DiscoverAsync(inventory, true, cancellation).ConfigureAwait(false);
            return await callback(provider, inventory, found, Current, installed).ConfigureAwait(false);
        }, cancellation).ConfigureAwait(false);
    }

    private DiscoveryRoots ReadRoots(IReadOnlyList<AutomationRoot> roots, (string ExtensionId, string ProviderId) selected, string? vendor)
    {
        var layouts = activator.Emulators.UseAsync(selected.ExtensionId, selected.ProviderId,
            (provider, current) => { current(); return ValueTask.FromResult(provider.Layouts
                .Where(layout => vendor is null || StringComparer.OrdinalIgnoreCase.Equals(vendor, layout.Vendor)).Select(layout => layout with {
                InstallHints = layout.InstallHints.ToArray() }).ToArray()); },
            default).AsTask().GetAwaiter().GetResult();
        var hints = layouts.SelectMany(layout => layout.InstallHints).Distinct().ToArray();
        if (hints.Length is < 1 or > 64 || hints.Any(value => value.Length is < 1 or > 128 || value.Any(char.IsControl)))
            throw new IOException("emulator_install_hints_invalid");
        var desktop = layouts.Any(layout => layout.Vendor == BlueStacksDesktopInstallation.Vendor)
            ? (desktopReader ?? BlueStacksDesktopInstallation.Read)() : null;
        return new(EmulatorRoots.Read(roots, registry, sharedDataRoot, layouts, desktop), desktop);
    }

    private AutomationCatalog ReadCatalog(long revision)
    {
        lease.VerifyHeld(instance); var catalog = new AutomationDefinitionStore(database).Read();
        if (catalog.Revision != revision) throw new IOException("emulator_catalog_revision_conflict"); return catalog;
    }
    private static EmulatorRoot RootFor(IReadOnlyList<EmulatorRoot> roots, string path) => roots.Where(root =>
        path.StartsWith(root.Path.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        .OrderByDescending(root => root.Path.Length).FirstOrDefault() ?? throw new IOException("emulator_root_unbound");
    private static EmulatorTargetSelection Selection(EmulatorTarget target, Guid root, string directory, (string ExtensionId, string ProviderId) owner) => new()
    { Vendor = EmulatorTargetProof.Vendor(target.Installation.Vendor), RootId = root.ToString("D"), TargetId = target.Id,
        Generation = EmulatorTargetProof.Generation(target, PhysicalObjectIdentity.Read(directory)), ExtensionId = owner.ExtensionId, ProviderId = owner.ProviderId };

    public void Dispose() => _blueStacksAdb.Dispose();
}
