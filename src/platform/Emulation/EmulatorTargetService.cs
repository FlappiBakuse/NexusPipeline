using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Emulation;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Networking;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Emulation;

internal sealed record DiscoveredEmulatorView(string Vendor, string DisplayName, EmulatorIdentification Identification,
    string Status, int? Port);
internal sealed record EmulatorVendorInventory(string Vendor, IReadOnlyList<DiscoveredEmulatorView> Instances,
    IReadOnlyList<EmulatorDiagnostic> Diagnostics);
internal sealed record EmulatorDiscoveryView(string State, long CatalogRevision, IReadOnlyList<EmulatorVendorInventory> Vendors);
internal sealed record EmulatorPlanSource(Guid InstanceId, string Endpoint, string AdbPath, EmulatorTargetFrozen? Target,
    ExecutionPlanExtensionLocksItem? Lock);

[SupportedOSPlatform("windows")]
internal sealed class EmulatorTargetService(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
    InstanceLease lease, ResourceLeaseManager resources, PayloadApplyRoots payloadRoots, ExtensionActivator activator,
    Func<IEnumerable<string>>? registry, string? sharedDataRoot, Func<BlueStacksDesktopInstallation?>? desktopReader,
    Func<EmulatorLayout, string, string, bool>? verifyFixture = null) : IDisposable
{
    private sealed record DiscoveryRoots(IReadOnlyList<EmulatorRoot> Roots, BlueStacksDesktopInstallation? Desktop);
    internal sealed record RuntimeEndpoint(string InstallationRoot, int? ProcessId, IReadOnlyList<string> Workers, bool VendorReportsProcessId = true,
        MuMuLiveInstance? MuMu = null);
    private readonly EmulatorInstalledReader _installed = new(instance, database, contracts, payloadRoots, activator);
    private readonly BlueStacksAdbServer _blueStacksAdb = new();

    internal void RequireAndroid(AutomationScript script) => _installed.RequireAndroid(script);

    internal async ValueTask<EmulatorDiscoveryView> DiscoverAsync(long? revision, IReadOnlyList<Guid> rootIds,
        Action authorize, CancellationToken cancellation)
    {
        authorize();
        var catalog = ReadCatalog(revision);
        var selected = rootIds.Select(id => catalog.Roots.SingleOrDefault(value => value.Id == id)
            ?? throw new IOException("emulator_root_missing")).ToArray();
        if (lease.DebugSession is { IsSimulation: true } session)
        {
            cancellation.ThrowIfCancellationRequested();
            return DebugSimulationData.DiscoverEmulators(instance, session, catalog);
        }
        var providers = activator.Emulators.List();
        var targets = new List<DiscoveredEmulatorView>();
        var diagnostics = new List<EmulatorDiagnostic>();
        foreach (var owner in providers)
        {
            var roots = ReadRoots(selected, owner, null);
            await UseAsync(roots, authorize, (provider, inventory, discovery, current, _) =>
            {
                diagnostics.AddRange(discovery.Diagnostics.Select(value => value with { Vendor = EmulatorTargetProof.Vendor(value.Vendor) }));
                foreach (var (source, candidate) in discovery.Sources.SelectMany(source =>
                    source.Enumeration.Instances.Select(candidate => (source, candidate))))
                {
                    var installation = source.Installation;
                    var vendor = EmulatorTargetProof.Vendor(installation.Vendor);
                    try
                    {
                        var port = candidate.CandidatePorts.Count == 1 ? candidate.CandidatePorts[0] : (int?)null;
                        var endpoint = port.HasValue ? "127.0.0.1:" + port.Value : null;
                        var target = new EmulatorTarget(candidate.TargetId ?? throw new IOException("emulator_target_missing"),
                            installation, candidate, endpoint ?? "", "");
                        var directory = inventory.InstanceDirectory(target, provider.Describe(target));
                        var generation = EmulatorTargetProof.Generation(target, PhysicalObjectIdentity.Read(directory));
                        var running = candidate.IsRunning ?? IsDesktopRunning(target, port);
                        targets.Add(new(vendor, candidate.DisplayName, new(owner.ExtensionId, owner.ProviderId, installation.RootPath,
                            candidate.Identity, target.Id, generation, endpoint), running ? "online" : "stopped", port));
                    }
                    catch (Exception error) when (error is EmulatorException or IOException or ArgumentException)
                    {
                        diagnostics.Add(new(vendor, installation.Id, error is EmulatorException refused ? refused.Code : "emulator_target_unavailable"));
                    }
                }
                current();
                return ValueTask.FromResult(true);
            }, cancellation, owner, null).ConfigureAwait(false);
        }
        var groups = catalog.EmulatorGroups.Where(value => value.Vendor == EmulatorVendor.Adb).Select(value => value.Id).ToHashSet();
        targets.AddRange(catalog.EmulatorInstances.Where(value => groups.Contains(value.GroupId)).Select(value =>
            new DiscoveredEmulatorView("adb", value.DisplayName, value.Identification, "unknown",
                System.Net.IPEndPoint.Parse(value.Identification.Endpoint!).Port)));
        var vendors = Enum.GetValues<EmulatorVendor>().Select(EmulatorCatalogPolicy.Vendor).Select(vendor =>
            new EmulatorVendorInventory(vendor, targets.Where(value => value.Vendor == vendor).Distinct().ToArray(),
                (providers.Count == 0 && vendor != "adb" ? new[] { new EmulatorDiagnostic(vendor, null, "emulator_provider_unavailable") } :
                    diagnostics.Where(value => value.Vendor == vendor).Distinct()).ToArray())).ToArray();
        authorize();
        if (revision.HasValue) _ = ReadCatalog(revision);
        return new(targets.Count == 0 ? "unavailable" : diagnostics.Count == 0 && providers.Count != 0 ? "discovered" : "partial",
            catalog.Revision, vendors);
    }

    private static bool IsDesktopRunning(EmulatorTarget target, int? port)
    {
        if (target.Installation.Vendor != BlueStacksDesktopInstallation.Vendor || port is null) return false;
        try { return BlueStacksDesktopAttachment.Read(target) is not null; }
        catch (IOException) { return false; }
    }

    internal EmulatorPlanSource Capture(AutomationScript script, ManagedEmulatorInstance managed, EmulatorVendor vendor)
    {
        _installed.RequireAndroid(script);
        if (script.Target?.Android?.EmulatorInstanceId != managed.Id) throw new IOException("emulator_selection_required");
        var expected = managed.Identification;
        if (vendor == EmulatorVendor.Adb) return CaptureManual(managed);
        var root = new AutomationRoot(managed.Id, managed.Revision, managed.DisplayName, AutomationRootKind.External, expected.InstallPath!);
        var owner = activator.Emulators.Select(expected.ExtensionId!, expected.ProviderId!);
        var all = ReadRoots([root], owner, null);
        return UseAsync(all, () => lease.VerifyHeld(instance), (provider, inventory, discovery, current, installed) =>
        {
            var target = provider.Select(discovery.Sources, expected.TargetId!, expected.Endpoint, true);
            var description = provider.Describe(target);
            var directory = inventory.InstanceDirectory(target, description);
            var selection = Selection(target, managed.Id, directory, owner);
            if (selection.Vendor != EmulatorCatalogPolicy.Vendor(vendor) || selection.Generation != expected.Generation ||
                target.Instance.Identity != expected.NativeSelector ||
                !StringComparer.OrdinalIgnoreCase.Equals(target.Installation.RootPath, root.Path) || target.Installation.Adb is null)
                throw new IOException("emulator_selection_changed");
            current();
            var blobs = new RuntimePayloadStore(instance, contracts);
            var manifest = blobs.PersistContent(installed.ManifestBytes, default);
            var identity = PhysicalObjectIdentity.Read(directory);
            var extensionLock = new ExecutionPlanExtensionLocksItem { ExtensionId = installed.Installed.ExtensionId, PackageVersion = installed.Installed.Package.PackageVersion,
                SdkVersion = installed.SdkVersion, ContractFingerprint = installed.ContractFingerprint,
                ManifestSha256 = manifest.Sha256, PackageSha256 = installed.Installed.Package.ArchiveSha256 };
            var adb = ExecutionHookImages.Capture(target.Installation.Adb.Path, true, null);
            var attached = BlueStacksDesktopAttachment.Read(target);
            var transport = attached is null ? null : _blueStacksAdb.Reserve(adb, instance.InstanceId);
            var proof = new EmulatorSourceProof(EmulatorTargetProof.Format, EmulatorTargetProof.Version, selection, target.Installation.Id,
                target.Instance.Identity, target.Instance.ControlName, target.Instance.Index, directory,
                new() { VolumeSerial = identity.VolumeSerial, FileId = identity.FileId },
                ExecutionHookImages.Capture(target.Installation.Control.Path, true, null), adb, target.Endpoint,
                new() { RelativePath = manifest.RelativePath, SizeBytes = manifest.SizeBytes, Sha256 = manifest.Sha256 }, extensionLock,
                installed.Activation.ToString("D"), installed.Installed.Revision)
                { ProviderId = owner.ProviderId,
                    Launch = description.Launch is { } launch ? EmulatorTargetProof.Command(launch, target) : null,
                    Quit = description.Quit is { } quit ? EmulatorTargetProof.Command(quit, target) : null,
                    AttachedPlayer = attached, AdbTransport = transport };
            current();
            return ValueTask.FromResult(new EmulatorPlanSource(managed.Id, target.Endpoint, adb.Path, EmulatorTargetProof.Freeze(proof, blobs), extensionLock));
        }, default, owner, null).AsTask().GetAwaiter().GetResult();
    }

    internal static EmulatorPlanSource CaptureManual(ManagedEmulatorInstance managed) =>
        new(managed.Id, ExecutionAndroidCommands.Endpoint(managed.Identification.Endpoint!),
            ManagedAdbPath(managed.Identification.AdbPath), null, null);

    internal static string ManagedAdbPath(string? configured)
    {
        if (configured is not null) return configured;
        var sdk = Environment.GetEnvironmentVariable("ANDROID_HOME");
        var candidates = new List<string>();
        if (sdk is not null && Path.IsPathFullyQualified(sdk)) candidates.Add(Path.Combine(sdk, "platform-tools", "adb.exe"));
        candidates.AddRange((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(Path.IsPathFullyQualified).Select(path => Path.Combine(path, "adb.exe")));
        return candidates.FirstOrDefault(File.Exists) ?? throw new IOException("emulator_adb_tool_unavailable");
    }

    internal void RequireCurrent(EmulatorTargetFrozen target, AutomationScript script)
    {
        lease.VerifyHeld(instance); _installed.RequireAndroid(script);
        var installed = _installed.Open(target.ExtensionId, "emulator.provide");
        if (installed.Installed.Revision != target.InstalledRevision || installed.Installed.Package.ArchiveSha256 != target.PackageSha256 ||
            installed.Activation.ToString("D") != target.ActivationId) throw new IOException("emulator_activation_changed");
        EmulatorTargetProof.RequireCurrent(target);
    }

    internal void RequireRuntime(ExecutionTargetAndroid android, Guid scriptId) => RequireRuntimeAsync(android, scriptId, default, false).AsTask().GetAwaiter().GetResult();

    internal async ValueTask RequireRuntimeAsync(ExecutionTargetAndroid android, Guid scriptId, CancellationToken cancellation, bool waitForRunning, bool managerCommand = false)
    {
        cancellation.ThrowIfCancellationRequested();
        var frozen = android.Emulator ?? throw new IOException("emulator_selection_required");
        var catalog = new AutomationDefinitionStore(database).Read();
        var script = catalog.Scripts.SingleOrDefault(value => value.Id == scriptId) ?? throw new IOException("emulator_script_missing");
        RequireCurrent(frozen, script);
        var proof = EmulatorTargetProof.Read(frozen, android, new RuntimePayloadStore(instance, contracts));
        var managed = catalog.EmulatorInstances.SingleOrDefault(value => value.Id.ToString("D") == frozen.Selection.EmulatorInstanceId)
            ?? throw new IOException("emulator_instance_missing");
        if (script.Target?.Android?.EmulatorInstanceId != managed.Id || managed.Identification.Generation != frozen.Selection.Generation)
            throw new IOException("emulator_selection_changed");
        var root = new AutomationRoot(managed.Id, managed.Revision, managed.DisplayName, AutomationRootKind.External,
            managed.Identification.InstallPath ?? throw new IOException("emulator_root_missing"));
        var owner = activator.Emulators.Select(frozen.ExtensionId, frozen.ProviderId);
        var roots = ReadRoots([root], owner, frozen.Selection.Vendor);
        ValueTask<RuntimeEndpoint> Resolve() =>
            UseAsync(roots, () => lease.VerifyHeld(instance),
            async (provider, inventory, found, current, installed) =>
        {
            var mumu = StringComparer.OrdinalIgnoreCase.Equals(frozen.Selection.Vendor, EmulatorVendorInstallation.MuMuVendor);
            var target = mumu ? SelectMuMuRuntime(found.Sources, frozen.Selection.TargetId, android.Endpoint) :
                provider.Select(found.Sources, frozen.Selection.TargetId, android.Endpoint, true);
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
            MuMuLiveInstance? live = null;
            if (mumu && !managerCommand)
            {
                var index = target.Instance.Index ?? throw new IOException("emulator_mapping_changed");
                var result = await inventory.ReadMuMuInstanceAsync(target.Installation, index, cancellation).ConfigureAwait(false);
                if (result.State != "completed" || result.ExitCode != 0) throw new IOException("emulator_mapping_changed");
                live = MuMuInfoParser.ReadLiveInstance(result.StandardOutput, index, android.Endpoint);
            }
            current();
            return new RuntimeEndpoint(target.Installation.RootPath, target.Instance.ProcessId, workers.ToArray(), !mumu, live);
        }, cancellation, owner, frozen.Selection.Vendor);
        var admission = await Resolve().ConfigureAwait(false);
        if (!waitForRunning)
        {
            if (admission.MuMu is { HasMapping: false }) throw new IOException("emulator_mapping_changed");
            return;
        }

        var endpoint = ExecutionAndroidCommands.Endpoint(android.Endpoint);
        var port = int.Parse(endpoint.AsSpan(endpoint.LastIndexOf(':') + 1), System.Globalization.CultureInfo.InvariantCulture);
        await WaitForEndpointAsync(port, frozen.InstanceDirectory, admission, Resolve,
            () => RequireCurrent(frozen, script), TimeProvider.System, cancellation).ConfigureAwait(false);
    }

    private static EmulatorTarget SelectMuMuRuntime(IReadOnlyList<EmulatorSource> sources, string selectedId, string endpoint)
    {
        var targets = sources.Where(source => source.Installation.Vendor == EmulatorVendorInstallation.MuMuVendor).SelectMany(source =>
            source.Enumeration.Instances.Select(candidate => (source.Installation, Instance: candidate))).ToArray();
        var matching = targets.Where(target => target.Instance.TargetId == selectedId).ToArray();
        var port = System.Net.IPEndPoint.Parse(endpoint).Port;
        if (matching.Length != 1 || targets.Any(target => target != matching[0] && target.Instance.CandidatePorts.Contains(port)))
            throw new IOException("emulator_mapping_changed");
        return new(selectedId, matching[0].Installation, matching[0].Instance, endpoint, "");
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
                if (admission.MuMu is not null || admission.VendorReportsProcessId && admission.ProcessId != pid)
                {
                    var current = await resolve().ConfigureAwait(false);
                    if (!StringComparer.OrdinalIgnoreCase.Equals(current.InstallationRoot, admission.InstallationRoot))
                        throw new IOException("emulator_mapping_changed");
                    admission = current;
                }
                if (admission.MuMu is not { HasMapping: false } &&
                    (!admission.VendorReportsProcessId || admission.ProcessId is > 0 and int mapped && OwnsProcess(mapped)) &&
                    LoopbackTcpPeer.ObserveListener(port) == listener)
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
        var installed = _installed.Open(selected.ExtensionId, "emulator.provide");
        return await activator.Emulators.UseAsync(selected.ExtensionId, selected.ProviderId, async (provider, active) =>
        {
            void Current() { authorize(); lease.VerifyHeld(instance); active(); _installed.Require(installed); }
            Current();
            await using var inventory = EmulatorInventoryScope.Prepare(instance, lease, resources,
                roots.Roots.Select(value => value.Path).ToArray(), Current, TimeSpan.FromMinutes(1), roots.Desktop, vendor,
                roots.Roots.Where(value => value.IsInstallationCandidate).Select(value => value.Path), verifyFixture);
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

    private AutomationCatalog ReadCatalog(long? revision)
    {
        lease.VerifyHeld(instance);
        var catalog = new AutomationDefinitionStore(database).Read();
        if (revision.HasValue && catalog.Revision != revision.Value) throw new AutomationConflictException();
        return catalog;
    }

    private static EmulatorTargetSelection Selection(EmulatorTarget target, Guid managedId, string directory, (string ExtensionId, string ProviderId) owner) => new()
    {
        Vendor = EmulatorTargetProof.Vendor(target.Installation.Vendor), EmulatorInstanceId = managedId.ToString("D"), TargetId = target.Id,
        Generation = EmulatorTargetProof.Generation(target, PhysicalObjectIdentity.Read(directory)), ExtensionId = owner.ExtensionId, ProviderId = owner.ProviderId
    };

    public void Dispose() => _blueStacksAdb.Dispose();
}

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
        var manifest = ExtensionManifestAdmission.ReadAdmitted(bytes, id);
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
