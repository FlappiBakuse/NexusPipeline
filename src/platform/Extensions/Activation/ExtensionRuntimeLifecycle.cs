using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
public sealed class ExtensionRuntimeLifecycle : IExtensionRuntimeLifecycle, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly InstanceLease _lease;
    private readonly ContractReader _contracts;
    private readonly PayloadApplyRoots _roots;
    private readonly ResourceLeaseManager _resources;
    private readonly RecoveryIndex _recovery;
    private readonly Dictionary<string, string> _failures = new(StringComparer.Ordinal);
    private readonly HashSet<string> _removed = new(StringComparer.Ordinal);
    private readonly HashSet<string> _waiting = new(StringComparer.Ordinal);
    private Task? _start;
    private bool _stopping;
    private InstalledPortDependencies? _ports;
#if NEXUS_FAST_BUILD
    private readonly IReadOnlyDictionary<string, FastExtensionPayload> _development;
    internal bool OwnsDevelopment(string id) => _development.ContainsKey(id);
#endif
    internal InstanceLease InstanceLease => _lease;
    internal ExtensionActivator Activator { get; }
    internal ExtensionCatalogStore? Catalog { get; }
    internal ExtensionReleaseTrust? ReleaseTrust { get; }
    public bool HasReleaseTrust => Catalog is not null;

    public ExtensionRuntimeLifecycle(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ContractReader contracts, PayloadApplyRoots roots, ResourceLeaseManager resources, RecoveryIndex recovery,
        ExecutionProviderRegistry providers, ExtensionReleaseTrust? releaseTrust)
        : this(instance, database, lease, contracts, roots, resources, recovery, providers, releaseTrust, null) { }

    internal ExtensionRuntimeLifecycle(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ContractReader contracts, PayloadApplyRoots roots, ResourceLeaseManager resources, RecoveryIndex recovery,
        ExecutionProviderRegistry? providers, ExtensionReleaseTrust? releaseTrust, ExtensionActivator? activator)
    {
        lease.VerifyHeld(instance);
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot ||
            !resources.UsesRecoveryIndex(recovery)) throw new IOException("extension_runtime_instance_unbound");
        _instance = instance; _database = database; _lease = lease; _contracts = contracts;
        _roots = roots; _resources = resources; _recovery = recovery;
        Activator = activator ?? new(contracts, lease, resources, providers);
        lease.RequireExtensionActivator(Activator, resources);
        ReleaseTrust = releaseTrust;
        if (releaseTrust is not null)
            Catalog = new(instance, database, lease, resources, contracts, new(contracts, releaseTrust.Policy));
#if NEXUS_FAST_BUILD
        _development = FastExtensionPayloads.ForApplication(roots.HostPayloadRoot, contracts);
#endif
    }

    public void ConfigurePorts(InstalledPortDependencies dependencies)
    {
        lock (_gate)
        {
            if (_start is not null || _stopping) throw new IOException("extension_runtime_already_started");
            _ = new InstalledPortFactory(_instance, _database, _lease, _resources, Activator, _contracts, _recovery, dependencies);
            _ports = dependencies;
        }
    }

    public ITaskAdapterPort CreateAdapterPort(SecretAccessPolicy secrets) => CreateAdapterService(secrets);

    internal TaskAdapterService CreateAdapterService(SecretAccessPolicy secrets)
    {
        lock (_gate)
        {
            if (_start is not null || _stopping) throw new IOException("extension_runtime_already_started");
            if (!ReferenceEquals(_ports?.SecretAuthorization, secrets)) throw new IOException("adapter_secret_policy_owner_unbound");
            return new(_instance, _database, _lease, _resources, _contracts, _roots, Activator, secrets);
        }
    }

    public IReadOnlyList<ExtensionRuntimeState> ReadStates()
    {
        _lease.VerifyHeld(_instance);
        var settings = new HostSettingsStore(_database).Read();
        var active = Activator.ReadPublishedScopes().ToDictionary(item => item.ExtensionId, item => item.ActivationId, StringComparer.Ordinal);
        var states = new List<ExtensionRuntimeState>();
        foreach (var id in ExtensionInstalledRows.ReadIds(_database, installedOnly: false))
        {
#if NEXUS_FAST_BUILD
            if (_development.ContainsKey(id)) continue;
#endif
            var installed = ExtensionInstalledRows.Read(_database, id);
            if (installed is null) continue;
            var desired = settings.Values.Extensions.Any(item => item.ExtensionId == id && item.Enabled);
            var manifest = installed.Metadata.IsInstalled ? new ExtensionManifestAdmission(_contracts).ReadCurrent(installed.ManifestBytes, id) : null;
            var metadata = ExtensionMetadataReader.Read(manifest?.Metadata);
            states.Add(new(id, installed.Metadata.Revision, installed.Metadata.IsInstalled, desired,
                active.TryGetValue(id, out var activation) ? activation : null,
                installed.Metadata.IsInstalled ? InstalledFailure(id, desired, installed) : null)
            {
                PackageVersion = manifest?.PackageVersion, Kind = manifest?.Kind, ArtifactName = manifest?.ArtifactName,
                Capabilities = manifest?.Capabilities ?? [], IsUnofficial = installed.Catalog is null,
                Metadata = metadata is null ? null : metadata with { CreatedAt = installed.CreatedAt, UpdatedAt = installed.UpdatedAt }
            });
        }
#if NEXUS_FAST_BUILD
        foreach (var (id, payload) in _development)
        {
            var manifest = payload.Manifest;
            var desired = payload.Enabled(_database);
            states.Add(new(id, payload.Evidence.Metadata.Revision, true, desired,
                active.TryGetValue(id, out var activation) ? activation : null, Failure(id, desired, null))
            {
                PackageVersion = manifest.PackageVersion, Kind = manifest.Kind, ArtifactName = manifest.ArtifactName,
                Capabilities = manifest.Capabilities, IsUnofficial = true, Metadata = ExtensionMetadataReader.Read(manifest.Metadata)
            });
        }
#endif
        return DebugSimulationExtensions.Project(_lease.ActiveDebugProfile, states.AsReadOnly());
    }

    private string? InstalledFailure(string id, bool desired, ExtensionInstallation installed)
    {
        lock (_gate) if (_waiting.Contains(id)) return "extension_files_removed";
        if (!_lease.IsSimulation)
        {
            var target = PathGuard.Resolve(_roots.ExtensionPayloadRoot, id);
            if (Directory.Exists(target) && (!File.Exists(PathGuard.Resolve(target, "manifest.json")) ||
                PhysicalObjectIdentity.Read(target) != installed.RootIdentity))
                return "extension_files_changed";
        }
        return Failure(id, desired, installed.KeyId);
    }

    private string? Failure(string id, bool desired, string? keyId)
    {
        if (desired && keyId is not null && !HasReleaseTrust) return "extension_release_trust_unprovisioned";
        if (desired && _lease.IsSimulation && !DebugExtensionFixtures.MayActivate(id)) return DebugSimulationExtensions.ReadOnly;
        lock (_gate) return _failures.GetValueOrDefault(id);
    }

    internal (string[] Removed, string[] Waiting) ReadExternalRemovals()
    { lock (_gate) return (_removed.ToArray(), _waiting.ToArray()); }

    internal Task ReconcileChangedFilesAsync(CancellationToken cancellation) => ReconcileFilesAsync(cancellation);

    public async Task ReconcileFilesAsync(CancellationToken cancellation)
    {
        if (_lease.IsSimulation) return;
        var service = new ExtensionInstallService(_instance, _database, _lease, _contracts, _roots, _resources, this);
        foreach (var id in ExtensionInstalledRows.ReadIds(_database, installedOnly: true))
        {
            cancellation.ThrowIfCancellationRequested();
            var target = PathGuard.Resolve(_roots.ExtensionPayloadRoot, id);
            if (Path.Exists(target))
            {
                lock (_gate) _waiting.Remove(id);
                continue;
            }
            if (Directory.Exists(AtomicDirectorySwap.BackupPath(_roots.ExtensionPayloadRoot, id))) continue;
            var installed = ExtensionInstalledRows.Read(_database, id);
            if (installed is not { Metadata.IsInstalled: true }) continue;
            var settings = new HostSettingsStore(_database).Read();
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
                timeout.CancelAfter(TimeSpan.FromMilliseconds(250));
                await service.RunAsync(Guid.NewGuid(), "host:external-removal",
                    new(PayloadAction.Remove, id, installed.Metadata.Revision, settings.Revision, null, null),
                    timeout.Token, missingOnly: true).ConfigureAwait(false);
                lock (_gate) { _removed.Add(id); _waiting.Remove(id); }
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            { lock (_gate) _waiting.Add(id); }
        }
    }

    internal async ValueTask<ExtensionApplyActivation> PrepareAsync(ExtensionInstallation installed, ResourceOperationLease root,
        ExtensionActivator.ApplyReservation reservation, CancellationToken cancellation)
    {
        if (installed.KeyId is { } key && ReleaseTrust?.Policy.KeyFingerprint(key) != installed.KeyFingerprint)
            throw new IOException("extension_release_trust_unprovisioned");
        var evidence = installed.Open(_roots.ExtensionPayloadRoot);
        var manifest = new ExtensionManifestAdmission(_contracts).ReadCurrent(installed.ManifestBytes, evidence.Metadata.ExtensionId);
        var held = TreeReadLease.Acquire(evidence.TargetPath, evidence.ParentIdentity, evidence.Tree);
        var source = new InstalledActivation(_instance, _database, _lease, reservation, root, evidence, manifest,
            installed.ManifestBytes, held, installed.Archive, cancellation);
        try { return await reservation.PrepareCandidateAsync(source).ConfigureAwait(false); }
        catch { await source.DisposeAsync().ConfigureAwait(false); throw; }
    }

    public async Task<ExtensionRuntimeState> ReconcileAsync(ExtensionRuntimeSelection selection, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ExtensionIdentifiers.Require(selection.ExtensionId);
        if (!DebugExtensionFixtures.MayActivate(selection.ExtensionId)) _lease.RequireReal();
        return await ReconcileCoreAsync(selection, cancellation).ConfigureAwait(false);
    }

    private async Task<ExtensionRuntimeState> ReconcileCoreAsync(ExtensionRuntimeSelection selection, CancellationToken cancellation)
    {
        var id = selection.ExtensionId;
        lock (_gate) if (_stopping) throw new IOException("extension_runtime_stopping");
        using var root = await ReservePreferenceAsync(id, cancellation).ConfigureAwait(false);
        var current = ReadStates().SingleOrDefault(item => item.ExtensionId == id) ?? throw new IOException("extension_not_installed");
        if (selection.ExpectedInstalledRevision != current.InstalledRevision ||
            selection.ExpectedSettingsRevision != new HostSettingsStore(_database).Read().Revision)
            throw new IOException("extension_runtime_revision_conflict");
        if (current.DesiredEnabled && !current.IsInstalled) throw new IOException("extension_not_installed");
        if (current.DesiredEnabled && current.ActivationId.HasValue) return current;
        using var reservation = await Activator.ReserveForApplyAsync(root, id, cancellation, false).ConfigureAwait(false);
        try
        {
            if (current.DesiredEnabled)
            {
                var installed = ExtensionInstalledRows.Read(_database, id);
#if NEXUS_FAST_BUILD
                if (_development.TryGetValue(id, out var payload))
                {
                    var source = new InstalledActivation(_instance, _database, _lease, reservation, root, payload.Evidence,
                        payload.Manifest, payload.ReadManifest(), payload.Hold(), payload.IndexProof, cancellation,
                        () => payload.Enabled(_database), payload.ReadProviderInputs);
                    await using (source)
                    await using (var activation = await reservation.PrepareCandidateAsync(source).ConfigureAwait(false))
                        activation.Publish();
                }
                else
#endif
                {
                    await using var activation = await PrepareAsync(installed ?? throw new IOException("extension_not_installed"), root,
                        reservation, cancellation).ConfigureAwait(false);
                    activation.Publish();
                }
            }
            lock (_gate) _failures.Remove(id);
        }
        catch
        {
            lock (_gate) _failures[id] = "extension_preference_activation_failed";
            throw;
        }
        return ReadStates().Single(item => item.ExtensionId == id);
    }

    private async Task<ResourceOperationLease> ReservePreferenceAsync(string id, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return (await _resources.AcquireAsync(Guid.NewGuid(), [new("extension:" + id, ResourceClaimMode.Mutation),
                new("settings:host", ResourceClaimMode.Reference)], deadline.Token, _lease.PublishExecution).ConfigureAwait(false)).Lease
                ?? throw new IOException("extension_preference_resources_unavailable");
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        { throw new IOException("extension_preference_resources_unavailable"); }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_stopping) throw new IOException("extension_runtime_stopping");
            return _start ??= StartCoreAsync(cancellationToken);
        }
    }

    private async Task StartCoreAsync(CancellationToken cancellation)
    {
        await Task.Yield();
        if (!_lease.IsSimulation)
        {
            ExtensionInstallService.Recover(_database, _roots.ExtensionPayloadRoot);
            await ReconcileFilesAsync(cancellation).ConfigureAwait(false);
        }
        var settings = new HostSettingsStore(_database).Read().Revision;
        var states = ReadStates().Where(item => item.IsInstalled && item.DesiredEnabled && !item.ActivationId.HasValue &&
            (!_lease.IsSimulation || DebugExtensionFixtures.MayActivate(item.ExtensionId)));
        await Parallel.ForEachAsync(states, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellation },
            async (item, token) =>
            {
                try { await ReconcileCoreAsync(new(item.ExtensionId, item.InstalledRevision, settings), token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"extension_startup_activation_failed {item.ExtensionId} {error.GetType().Name}");
                    lock (_gate) _failures[item.ExtensionId] = "extension_startup_activation_failed";
                }
            }).ConfigureAwait(false);
    }

    public async Task StopAsync(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromSeconds(120)) throw new ArgumentOutOfRangeException(nameof(timeout));
        Task start;
        lock (_gate) { _stopping = true; start = _start ?? Task.CompletedTask; }
        var close = Activator.StopAllAsync(timeout);
        await Task.WhenAll(start, close).WaitAsync(timeout).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        _lease.ReleaseExtensionActivator(Activator, _resources);
    }
}
