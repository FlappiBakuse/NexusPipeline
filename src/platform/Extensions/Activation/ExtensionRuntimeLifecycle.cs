using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Execution;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
public sealed class ExtensionRuntimeLifecycle : IExtensionRuntimeLifecycle, IAsyncDisposable
{
    private readonly object _gate = new();
    private readonly object _listingGate = new();
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly InstanceLease _lease;
    private readonly ContractReader _contracts;
    private readonly PayloadApplyRoots _roots;
    private readonly ResourceLeaseManager _resources;
    private readonly RecoveryIndex _recovery;
    private readonly InstalledActivationService _activation;
    private readonly ExtensionFileReconciliation _files;
    private readonly InstalledExtensionFileProtection _fileProtection = new();
#if NEXUS_FAST_BUILD
    private readonly IReadOnlyDictionary<string, FastExtensionPayload> _development;
    internal bool OwnsDevelopment(string id) => _development.ContainsKey(id);
#endif
    private readonly Dictionary<string, string> _failures = new(StringComparer.Ordinal);
    private FileSystemWatcher? _watcher;
    private long _listingChanges;
    private long _fileChanges;
    private long _reconciledFiles = -1;
    private ((DatabaseVersion Database, long Local) Revision, IReadOnlyList<ExtensionRuntimeState> Items)? _listing;
    internal ChangeSignal FilesChanged { get; } = new();
    private Task? _start;
    private bool _stopping;
    private InstalledPortDependencies? _ports;
    internal InstanceLease InstanceLease => _lease;
    internal (string[] Removed, string[] Waiting) ReadExternalRemovals() => _files.ReadNotices();
    internal ExtensionActivator Activator { get; }
    internal ExtensionCatalogStore? Catalog { get; }
    internal ExtensionReleaseTrust? ReleaseTrust { get; }
    public bool HasReleaseTrust => Catalog is not null;

    public ExtensionRuntimeLifecycle(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ContractReader contracts, PayloadApplyRoots roots, ResourceLeaseManager resources, RecoveryIndex recovery,
        ExecutionProviderRegistry providers, ExtensionReleaseTrust? releaseTrust)
    {
        lease.VerifyHeld(instance);
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot ||
            !resources.UsesRecoveryIndex(recovery)) throw new IOException("extension_runtime_instance_unbound");
        _instance = instance; _database = database; _lease = lease; _contracts = contracts;
        _roots = roots; _resources = resources; _recovery = recovery;
#if NEXUS_FAST_BUILD
        _development = FastExtensionPayloads.ForApplication(roots.HostPayloadRoot, contracts);
#endif
        Activator = new(contracts, lease, resources, providers) { InstalledFiles = _fileProtection };
        Activator.PublishedChanged += InvalidateListing;
        _files = new(instance, database, lease, contracts, roots, resources, recovery, Activator);
        ReleaseTrust = releaseTrust;
        if (releaseTrust is not null)
        {
            Catalog = new(instance, database, lease, resources, contracts, new(contracts, releaseTrust.Policy));
        }
        _activation = new(instance, database, lease, contracts, roots, resources, recovery, Catalog, Activator);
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
            return new TaskAdapterService(_instance, _database, _lease, _resources, _contracts, _roots, Activator, secrets);
        }
    }

    public IReadOnlyList<ExtensionRuntimeState> ReadStates()
    {
        _lease.VerifyHeld(_instance);
        lock (_listingGate)
        {
            WatchFiles();
            var revision = ReadListingRevision();
            if (revision is { } value && _listing is { } cached && cached.Revision == value) return cached.Items;
            var listed = ReadStatesCore();
            if (revision is { } saved && ReadListingRevision() == saved) _listing = (saved, listed);
            return listed;
        }
    }

    private (DatabaseVersion Database, long Local)? ReadListingRevision() =>
        _database.ReadInstallationVersion(DatabaseDomain.Extensions | DatabaseDomain.System) is { } version
            ? (version, Interlocked.Read(ref _listingChanges)) : null;

    private IReadOnlyList<ExtensionRuntimeState> ReadStatesCore()
    {
        using var identity = InstanceReadScope.Hold(_instance, _contracts);
        using var reads = DatabaseReadScope.Hold(_database.DatabasePath);
        using var paths = DirectoryAttributeScope.Hold(_instance);
        var settings = new HostSettingsStore(_database).Read();
        var profile = _lease.ActiveDebugProfile;
        var project = DebugSimulationExtensions.ProjectsStates(profile);
        var active = Activator.ReadPublishedScopes().ToDictionary(item => item.ExtensionId, StringComparer.Ordinal);
        var result = new List<ExtensionRuntimeState>();
#if NEXUS_FAST_BUILD
        foreach (var payload in _development.Values)
            result.Add(ReadDevelopmentState(payload, settings.Values.Extensions, active.GetValueOrDefault(payload.Manifest.ExtensionId)?.ActivationId));
#endif
        foreach (var id in ExtensionInstalledRows.ReadIds(_database, false))
        {
#if NEXUS_FAST_BUILD
            if (_development.ContainsKey(id)) continue;
#endif
            var saved = new ExtensionInstalledEvidence(_instance, _database, _contracts, _roots).ReadCurrent(id)
                ?? throw new IOException("extension_runtime_installation_missing");
            var desired = settings.Values.Extensions.SingleOrDefault(item => item.ExtensionId == id)?.Enabled == true;
            string? failure;
            lock (_gate) _failures.TryGetValue(id, out failure);
            if (desired && saved.Metadata.IsInstalled && !HasReleaseTrust && saved.Operation.Source.Package?.Catalog is not null) failure = "extension_release_trust_unprovisioned";
            var physicalFailure = project ? null : ExtensionFileReconciliation.Observe(saved);
            NexusPipeline.Extensibility.Protocol.ExtensionManifest? manifest = null;
            if (saved.Metadata.IsInstalled && project)
                manifest = ExtensionDetailsReader.ReadArchivedListing(_instance, saved, _contracts);
            else if (saved.Metadata.IsInstalled)
            {
                try
                {
                    manifest = physicalFailure is null ? ExtensionDetailsReader.ReadListing(saved, _contracts) :
                        ExtensionDetailsReader.ReadArchivedListing(_instance, saved, _contracts);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    physicalFailure ??= "extension_files_changed";
                    manifest = ExtensionDetailsReader.ReadArchivedListing(_instance, saved, _contracts);
                }
            }
            failure = physicalFailure ?? failure;
            if (desired && saved.Metadata.IsInstalled && _lease.IsSimulation && !DebugExtensionFixtures.MayActivate(id) && failure is null)
                failure = DebugSimulationExtensions.ReadOnly;
            if (!saved.Metadata.IsInstalled) failure = null;
            result.Add(new(id, saved.Metadata.Revision, saved.Metadata.IsInstalled, desired,
                active.TryGetValue(id, out var scope) ? scope.ActivationId : null, failure)
                { PackageVersion = manifest?.PackageVersion, Kind = manifest?.Kind, ArtifactName = manifest?.ArtifactName,
                    Capabilities = manifest?.Capabilities ?? [], IsUnofficial = saved.Operation.Source.Package?.LocalApproval is not null, Metadata = ExtensionListingMetadata.Read(_database, saved,
                        ExtensionMetadataReader.Read(manifest?.Metadata)) });
        }
        return DebugSimulationExtensions.Project(profile, result.AsReadOnly());
    }

#if NEXUS_FAST_BUILD
    private ExtensionRuntimeState ReadDevelopmentState(FastExtensionPayload payload,
        IReadOnlyList<NexusPipeline.Core.Settings.ExtensionPreference> preferences, Guid? activation)
    {
        var manifest = payload.Manifest;
        var id = manifest.ExtensionId;
        var desired = preferences.SingleOrDefault(item => item.ExtensionId == id)?.Enabled ?? true;
        string? failure;
        lock (_gate) _failures.TryGetValue(id, out failure);
        if (desired && _lease.IsSimulation && !DebugExtensionFixtures.MayActivate(id))
            failure = DebugSimulationExtensions.ReadOnly;
        return new(id, payload.Evidence.Metadata.Revision, true, desired, activation, failure)
        {
            PackageVersion = manifest.PackageVersion, Kind = manifest.Kind, ArtifactName = manifest.ArtifactName,
            Capabilities = manifest.Capabilities, IsUnofficial = true, Metadata = ExtensionMetadataReader.Read(manifest.Metadata)
        };
    }

    private static IReadOnlyList<ResourceClaim> DevelopmentClaims(string id) =>
        [new("extension:" + id, ResourceClaimMode.Mutation), new("settings:host", ResourceClaimMode.Reference)];

    private async ValueTask ActivateDevelopmentAsync(ResourceOperationLease root,
        ExtensionActivator.ApplyReservation inventory, FastExtensionPayload payload, CancellationToken cancellation)
    {
        await using var source = PreparedExtensionActivation.PrepareDevelopment(_instance, _database, _lease, _contracts,
            _roots, root, inventory, payload, cancellation);
        await using var activation = await inventory.PrepareCandidateAsync(source).ConfigureAwait(false);
        activation.PublishInstalled();
        activation.CompleteDevelopment();
    }

    private async Task<ExtensionRuntimeState> ReconcileDevelopmentAsync(FastExtensionPayload payload,
        ExtensionRuntimeSelection selection, CancellationToken cancellation)
    {
        var id = selection.ExtensionId;
        using var root = await ReservePreferenceAsync(DevelopmentClaims(id), cancellation).ConfigureAwait(false);
        var intent = new HostSettingsStore(_database).Read();
        if (selection.ExpectedInstalledRevision != payload.Evidence.Metadata.Revision ||
            selection.ExpectedSettingsRevision != intent.Revision)
            throw new IOException("extension_runtime_revision_conflict");
        var desired = intent.Values.Extensions.SingleOrDefault(item => item.ExtensionId == id)?.Enabled ?? true;
        if (desired && Activator.ReadPublishedScopes().Any(item => item.ExtensionId == id))
            return ReadStates().Single(item => item.ExtensionId == id);
        using var inventory = await Activator.ReserveForApplyAsync(root, id, cancellation, false).ConfigureAwait(false);
        try
        {
            if (desired) await ActivateDevelopmentAsync(root, inventory, payload, cancellation).ConfigureAwait(false);
            SetFailure(id, null);
        }
        catch
        {
            SetFailure(id, "extension_preference_activation_failed");
            throw;
        }
        return ReadStates().Single(item => item.ExtensionId == id);
    }

    private async Task StartDevelopmentAsync(CancellationToken cancellation)
    {
        var selected = _development.Values.Where(payload => (!_lease.IsSimulation ||
            DebugExtensionFixtures.MayActivate(payload.Manifest.ExtensionId)) && payload.Enabled(_database));
        await Parallel.ForEachAsync(selected, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = cancellation },
            async (payload, token) =>
            {
                var id = payload.Manifest.ExtensionId;
                try
                {
                    using var root = await ReservePreferenceAsync(DevelopmentClaims(id), token).ConfigureAwait(false);
                    using var inventory = await Activator.ReserveForApplyAsync(root, id, token, false).ConfigureAwait(false);
                    await ActivateDevelopmentAsync(root, inventory, payload, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception error)
                {
                    Console.Error.WriteLine($"fast_extension_activation_failed {id} {error.GetType().Name} {error.HResult}");
                    SetFailure(id, "extension_startup_activation_failed");
                }
            }).ConfigureAwait(false);
    }
#endif

    public Task ReconcileFilesAsync(CancellationToken cancellation) => ReconcileFilesAsync(cancellation, force: true);

    internal Task ReconcileChangedFilesAsync(CancellationToken cancellation) => ReconcileFilesAsync(cancellation, force: false);

    private async Task ReconcileFilesAsync(CancellationToken cancellation, bool force)
    {
        lock (_listingGate) WatchFiles();
        var revision = Interlocked.Read(ref _fileChanges);
        if (!force && revision == Interlocked.Read(ref _reconciledFiles) && _files.ReadNotices().Waiting.Length == 0) return;
        if (await _files.ReconcileAsync(cancellation).ConfigureAwait(false))
            Interlocked.Exchange(ref _reconciledFiles, revision);
    }

    private void WatchFiles()
    {
        if (_watcher is not null || _stopping || !Directory.Exists(_roots.ExtensionPayloadRoot)) return;
        var watcher = new FileSystemWatcher(_roots.ExtensionPayloadRoot)
        {
            IncludeSubdirectories = true,
            NotifyFilter = NotifyFilters.DirectoryName | NotifyFilters.FileName | NotifyFilters.LastWrite
        };
        watcher.Changed += (_, _) => FileChanged();
        watcher.Created += (_, _) => FileChanged();
        watcher.Deleted += (_, _) => FileChanged();
        watcher.Renamed += (_, _) => FileChanged();
        watcher.Error += (_, _) => FileChanged();
        try { watcher.EnableRaisingEvents = true; _watcher = watcher; }
        catch { watcher.Dispose(); throw; }
    }

    private void FileChanged()
    {
        Interlocked.Increment(ref _fileChanges);
        InvalidateListing();
        FilesChanged.Pulse();
    }

    private void InvalidateListing() => Interlocked.Increment(ref _listingChanges);

    private void SetFailure(string id, string? failure)
    {
        lock (_gate)
        {
            if (failure is null) _failures.Remove(id);
            else _failures[id] = failure;
            InvalidateListing();
        }
    }

    public async Task<ExtensionRuntimeState> ReconcileAsync(ExtensionRuntimeSelection selection,
        CancellationToken acceptedHostCancellation)
    {
        ArgumentNullException.ThrowIfNull(selection); ExtensionIdentifiers.Require(selection.ExtensionId);
        if (!DebugExtensionFixtures.MayActivate(selection.ExtensionId)) _lease.RequireReal();
        if (selection.ExpectedInstalledRevision is < 1 or > 9007199254740991 ||
            selection.ExpectedSettingsRevision is < 0 or > 9007199254740991)
            throw new ArgumentException("extension_runtime_selection_invalid");
        _lease.VerifyHeld(_instance); acceptedHostCancellation.ThrowIfCancellationRequested();
        lock (_gate) if (_stopping) throw new IOException("extension_runtime_stopping");
#if NEXUS_FAST_BUILD
        if (_development.TryGetValue(selection.ExtensionId, out var payload))
            return await ReconcileDevelopmentAsync(payload, selection, acceptedHostCancellation).ConfigureAwait(false);
#endif
        if (!_lease.IsSimulation) await ReconcileFilesAsync(acceptedHostCancellation).ConfigureAwait(false);
        ExtensionProjectionPublication.PublishIfDirty(_instance, _database, _lease, _contracts, _roots, _resources, _recovery);
        var installed = new ExtensionInstalledEvidence(_instance, _database, _contracts, _roots).ReadCurrent(selection.ExtensionId)
            ?? throw new IOException("extension_not_installed");
        var intent = new HostSettingsStore(_database).ReadExtensionIntent(selection.ExtensionId, false);
        if (installed.Metadata.Revision != selection.ExpectedInstalledRevision || intent.SettingsRevision != selection.ExpectedSettingsRevision)
            throw new IOException("extension_runtime_revision_conflict");
        if (intent.DesiredEnabled && !installed.Metadata.IsInstalled) throw new IOException("extension_not_installed");
        if (intent.DesiredEnabled && !HasReleaseTrust && installed.Operation.Source.Package?.Catalog is not null)
            throw new IOException("extension_release_trust_unprovisioned");
        IReadOnlyList<ResourceClaim> claims = installed.Metadata.IsInstalled ? InstalledActivationOrigin.Claims(_instance, installed) :
            [new("extension:" + selection.ExtensionId, ResourceClaimMode.Mutation), new("settings:host", ResourceClaimMode.Reference),
                new("runtime:payloads", ResourceClaimMode.Reference)];
        using var root = await ReservePreferenceAsync(claims, acceptedHostCancellation).ConfigureAwait(false);
        var fresh = new ExtensionInstalledEvidence(_instance, _database, _contracts, _roots).ReadCurrent(selection.ExtensionId);
        if (fresh?.Metadata != installed.Metadata || new HostSettingsStore(_database)
                .ReadExtensionIntent(selection.ExtensionId, false) != intent) throw new IOException("extension_runtime_revision_conflict");
        if (intent.DesiredEnabled && Activator.ReadPublishedScopes().Any(item => item.ExtensionId == selection.ExtensionId))
            return ReadStates().Single(item => item.ExtensionId == selection.ExtensionId);
        using var inventory = await Activator.ReserveForApplyAsync(root, selection.ExtensionId, acceptedHostCancellation, false).ConfigureAwait(false);
        if (intent.DesiredEnabled)
        {
            try { _ = await _activation.ActivateReservedAsync(root, inventory, selection.ExtensionId, acceptedHostCancellation, null).ConfigureAwait(false); }
            catch
            {
                SetFailure(selection.ExtensionId, "extension_preference_activation_failed");
                throw;
            }
        }
        SetFailure(selection.ExtensionId, null);
        return ReadStates().Single(item => item.ExtensionId == selection.ExtensionId);
    }

    private async Task<ResourceOperationLease> ReservePreferenceAsync(IReadOnlyList<ResourceClaim> claims, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            return (await _resources.AcquireAsync(Guid.NewGuid(), claims, deadline.Token, null).ConfigureAwait(false)).Lease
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

    private async Task StartCoreAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        ExtensionProjectionPublication.PublishIfDirty(_instance, _database, _lease, _contracts, _roots, _resources, _recovery);
        if (!_lease.IsSimulation)
        {
            await new ExtensionRegistryRecovery(_instance, _database, _lease, _contracts, _roots, _resources, _recovery, this)
                .RestoreAsync(cancellationToken, SetFailure).ConfigureAwait(false);
            await ReconcileFilesAsync(cancellationToken).ConfigureAwait(false);
        }
        var evidence = new ExtensionInstalledEvidence(_instance, _database, _contracts, _roots);
        foreach (var id in ExtensionInstalledRows.ReadIds(_database, installedOnly: true))
        {
#if NEXUS_FAST_BUILD
            if (_development.ContainsKey(id)) continue;
#endif
            cancellationToken.ThrowIfCancellationRequested();
            try { if (evidence.ReadCurrent(id) is { } installed) _fileProtection.ProtectExisting(installed); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            { SetFailure(id, "extension_file_protection_failed"); }
        }
        var published = Activator.ReadPublishedScopes().Select(scope => scope.ExtensionId).ToHashSet(StringComparer.Ordinal);
        var selected = ReadEnabledInstallations().Where(id => (!_lease.IsSimulation || DebugExtensionFixtures.MayActivate(id)) &&
            !published.Contains(id) && !_database.ExtensionRecoveryBlocked(id));
#if NEXUS_FAST_BUILD
        selected = selected.Where(id => !_development.ContainsKey(id));
        await StartDevelopmentAsync(cancellationToken).ConfigureAwait(false);
#endif
        var executor = _lease.ExecutorIdentity;
        await Parallel.ForEachAsync(selected, new ParallelOptions
        {
            MaxDegreeOfParallelism = 4,
            CancellationToken = cancellationToken
        }, async (id, cancellation) =>
        {
            try { _ = await _activation.ActivateAsync(id, cancellation, executor).ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                SetFailure(id, "extension_startup_activation_failed");
            }
        }).ConfigureAwait(false);
    }

    private string[] ReadEnabledInstallations()
    {
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        // Larger installation evidence starts earlier so expensive activation does not occupy the final slot alone.
        var selected = HostSettingsRows.ReadCurrent(connection, transaction).Values.Extensions
            .Where(item => item.Enabled)
            .Select(item => ExtensionInstalledRows.ReadCurrentMetadata(connection, transaction, item.ExtensionId))
            .OfType<ExtensionInstalledMetadata>().Where(item => item.IsInstalled)
            .OrderByDescending(item => item.Footprint.SizeBytes).Select(item => item.ExtensionId).ToArray();
        transaction.Commit();
        return selected;
    }

    public async Task StopAsync(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromSeconds(120)) throw new ArgumentOutOfRangeException(nameof(timeout));
        Task start;
        lock (_gate) { _stopping = true; start = _start ?? Task.CompletedTask; }
        var close = Activator.StopAllAsync(timeout);
        await Task.WhenAll(start, close).WaitAsync(timeout).ConfigureAwait(false);
        lock (_listingGate) { _watcher?.Dispose(); _watcher = null; }
        _fileProtection.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        _lease.ReleaseExtensionActivator(Activator, _resources);
    }
}

[SupportedOSPlatform("windows")]
internal static class ExtensionProjectionPublication
{
    internal static void PublishIfDirty(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ContractReader contracts, PayloadApplyRoots roots, ResourceLeaseManager resources, RecoveryIndex recovery)
    {
        lease.VerifyHeld(instance);
        if (!resources.UsesRecoveryIndex(recovery)) throw new IOException("extension_publication_unbound");
        lease.PublishExecution(() =>
        {
            var registry = new OperationRecoveryStore(database);
            if (!registry.ReadActiveSnapshot().IsReady)
            {
                new RecoveryCoordinator(registry,
                    new AdmissionPublicationEvidence(instance, database, contracts, roots, default), recovery, null).VerifyAndPublish();
                ConfigurationRecoveryHolds.Publish(database, recovery, roots);
            }
            return true;
        });
    }
}
