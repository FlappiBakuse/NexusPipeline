using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
public sealed class ExtensionPackageService : IExtensionPackages, IAsyncDisposable
{
    private readonly RuntimeInstance _instance;
    private readonly InstanceLease _lease;
    private readonly NexusStateDatabase _database;
    private readonly ContractReader _contracts;
    private readonly ResourceLeaseManager _resources;
    private readonly ExtensionCatalogStore? _catalog;
    private readonly StoreHttpTransport? _transport;
    private readonly ExtensionInstallService _installs;
    private readonly LocalExtensionInstaller _local;
    private readonly LocalExtensionIntake _intake;
    private readonly ExtensionRuntimeLifecycle _runtime;
    private readonly SemaphoreSlim _refresh = new(1, 1);
    private readonly SemaphoreSlim _applyAndCleanup = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    public bool HasReleaseTrust => _lease.IsSimulation || _catalog is not null;

    public ExtensionPackageService(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ContractReader contracts, PayloadApplyRoots roots, ResourceLeaseManager resources, RecoveryIndex recovery,
        ExtensionRuntimeLifecycle runtime, Func<ProxyPreferences> readProxy, SecretFieldService secrets)
        : this(instance, database, lease, contracts, roots, resources, recovery, runtime,
            runtime.ReleaseTrust is null ? null : new ExtensionStoreNetwork(instance, database, lease, resources, readProxy, secrets).CreateClient) { }

    internal ExtensionPackageService(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ContractReader contracts, PayloadApplyRoots roots, ResourceLeaseManager resources, RecoveryIndex recovery,
        ExtensionRuntimeLifecycle runtime, Func<HttpClient>? createClient)
    {
        lease.VerifyHeld(instance); lease.RequireExtensionActivator(runtime.Activator, resources);
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot ||
            !resources.UsesRecoveryIndex(recovery)) throw new IOException("extension_package_service_unbound");
        _instance = instance; _database = database; _lease = lease; _contracts = contracts;
        _resources = resources; _catalog = runtime.Catalog;
        if (_catalog is not null)
        {
            _transport = new(contracts, runtime.ReleaseTrust!.Policy, createClient ?? throw new IOException("extension_transport_required"));
        }
        else if (createClient is not null) throw new IOException("extension_release_trust_unprovisioned");
        _installs = new(instance, database, lease, contracts, roots, resources, runtime, _transport);
        _local = new(instance, database, lease, contracts, roots, resources, runtime);
        _runtime = runtime;
        _intake = new(instance, database, contracts, roots, runtime, _installs, RefreshRealAsync,
            (directory, channel) => InstallLocalAsync(directory, channel, onlyUninstalled: true), _applyAndCleanup, _stopping.Token);
    }

    public LocalExtensionSnapshot ReadLocalIntake() => _lease.IsSimulation
        ? _lease.DebugExtensions?.ReadLocal() ?? new([], null, false, 0)
        : _intake.Read();

    public Task<LocalExtensionSnapshot> ScanLocalIntakeAsync()
    {
        return _lease.IsSimulation ? Task.FromResult(ReadLocalIntake()) : _intake.ScanAsync();
    }

    public Task<LocalExtensionApply> EnableLocalAsync(string candidateId, Guid operationId, string subject)
    {
        if (_lease.DebugExtensions is { } simulation)
            return Task.FromResult(_lease.PublishExecution(() => simulation.ApplyLocal(candidateId, operationId, subject, reject: false)));
        _lease.RequireReal();
        return _intake.EnableAsync(candidateId, operationId, subject);
    }

    internal LocalExtensionApply RejectLocal(string candidateId, Guid operationId, string subject)
    {
        var simulation = _lease.DebugExtensions ?? throw new ExtensionApplyException("extension_local_candidate_changed");
        return _lease.PublishExecution(() => simulation.ApplyLocal(candidateId, operationId, subject, reject: true));
    }

    internal async Task<HostCompletionDrain?> AdmitRestartAsync(Func<HostCompletionDrain?> admit, CancellationToken cancellation)
    {
        await _applyAndCleanup.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            cancellation.ThrowIfCancellationRequested();
            return admit();
        }
        finally { _applyAndCleanup.Release(); }
    }

    internal async Task InstallLocalAsync(string directory, ExtensionStoreChannel channel, bool onlyUninstalled)
    {
        _lease.RequireReal();
        RequireAvailable();
        await _refresh.WaitAsync(_stopping.Token).ConfigureAwait(false);
        try
        {
            await _local.InstallAllAsync(directory, channel, _stopping.Token, onlyUninstalled).ConfigureAwait(false);
        }
        finally { _refresh.Release(); }
    }

    public ExtensionCatalogView? ReadCached(ExtensionStoreChannel channel)
    {
        if (_lease.IsSimulation) return _lease.DebugExtensions?.ReadCatalog(channel);
        RequireAvailable(); var saved = _catalog!.ReadCached(channel);
        return saved is null ? null : View(saved);
    }

    public async Task<ExtensionCatalogDetails?> CatalogDetailsAsync(ExtensionCatalogIdentity identity,
        string extensionId, CancellationToken cancellationToken)
    {
        if (identity is null || !Enum.IsDefined(identity.Channel) ||
            extensionId is not { Length: >= 1 and <= 80 } || extensionId[0] is not (>= 'a' and <= 'z') ||
            extensionId[^1] == '-' || extensionId.Contains("--", StringComparison.Ordinal) ||
            extensionId.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
            throw new ArgumentException("extension_catalog_details_invalid");
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
        cancellation.Token.ThrowIfCancellationRequested();
        if (_lease.IsSimulation) return _lease.DebugExtensions?.ReadCatalogDetails(identity, extensionId);
        RequireAvailable();
        var catalog = _catalog!.ReadCached(identity.Channel);
        if (catalog is null || catalog.Identity != identity) return null;
        var entry = catalog.Entries.SingleOrDefault(item => item.ExtensionId == extensionId);
        if (entry is null) return null;
        using var content = _resources.TryAcquire(Guid.NewGuid(), [new("runtime:payloads", ResourceClaimMode.Reference)]).Lease
            ?? throw new IOException("extension_catalog_details_unavailable");
        var reference = new BlobReference($"blobs/content/{entry.ArtifactSha256}.bin", entry.ArtifactBytes, entry.ArtifactSha256);
        using var cached = File.Exists(ExtensionReceiptFiles.PackagePath(_instance, reference))
            ? new RuntimePayloadStore(_instance, _contracts).OpenVerified(reference) : null;
        if (cached is null) _lease.RequireReal();
        using var download = cached is null ? await OwnedExtensionDownload.Receive(_instance, _lease, _resources,
            Guid.NewGuid(), entry, (destination, token) => _transport!.Artifact(catalog, extensionId, destination, token),
            cancellation.Token).ConfigureAwait(false) : null;
        using var input = cached ?? download!.OpenRead();
        using var archive = ExtensionPackageArchive.Open(input, cancellation.Token);
        var manifestBytes = archive.ReadManifest(cancellation.Token);
        var manifest = new ExtensionManifestAdmission(_contracts).ReadCurrent(manifestBytes, extensionId);
        VerifiedExtensionPackage.RequireManifest(entry, manifest, manifestBytes, archive.Files);
        VerifiedExtensionPackage.RequireContents(manifest, archive, default);
        using var parsed = StrictJson.Parse(manifestBytes);
        var documents = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in new[] { "README.md", "README.en.md", "README.zh-CN.md",
            "CHANGELOG.md", "CHANGELOG.en.md", "CHANGELOG.zh-CN.md" })
            if (archive.ReadDocument(name, cancellation.Token) is { } bytes)
                documents.Add(name, new UTF8Encoding(false, true).GetString(bytes));
        cancellation.Token.ThrowIfCancellationRequested();
        var current = _catalog.ReadCached(identity.Channel);
        if (current?.Identity != identity || current.Entries.SingleOrDefault(item => item.ExtensionId == extensionId) != entry)
            throw new IOException("extension_catalog_details_changed");
        return new(identity, extensionId, entry.PackageVersion, parsed.RootElement.Clone(), documents);
    }

    internal bool IsAutomaticUpgrade(ExtensionStoreChannel channel, ExtensionCatalogEntry candidate, long expectedInstalledRevision)
    {
        RequireAvailable();
        var original = ExtensionInstalledRows.Read(_database, candidate.ExtensionId);
        if (original is null || !original.Metadata.IsInstalled || original.Metadata.Revision != expectedInstalledRevision) return false;
        var package = original.Metadata.Package;
        return AutomaticUpdatePolicy.ShouldUpgradeExtension(candidate.PackageVersion, package.PackageVersion,
            candidate.ArtifactSha256 == package.ArchiveSha256 && candidate.ManifestSha256 == package.ManifestSha256,
            channel == ExtensionStoreChannel.Develop, original.Catalog?.Channel == ExtensionStoreChannel.Develop);
    }

    public async Task<ExtensionCatalogView?> RefreshAsync(string subject, ExtensionStoreChannel channel,
        CancellationToken cancellationToken)
    {
        if (subject is not { Length: >= 1 and <= 256 } || subject.Any(char.IsControl) || !Enum.IsDefined(channel))
            throw new ArgumentException("extension_catalog_refresh_invalid");
        if (_lease.IsSimulation)
            return _lease.DebugExtensions is { } simulation
                ? _lease.PublishExecution(() => simulation.Refresh(channel), cancellationToken) : null;
        return await RefreshRealAsync(subject, channel, cancellationToken).ConfigureAwait(false);
    }

    private async Task<ExtensionCatalogView> RefreshRealAsync(string subject, ExtensionStoreChannel channel,
        CancellationToken cancellationToken)
    {
        _lease.RequireReal();
        RequireAvailable();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _stopping.Token);
        await _refresh.WaitAsync(cancellation.Token).ConfigureAwait(false);
        try
        {
            RequireAvailable();
            var catalog = await _transport!.Catalog(channel, cancellation.Token).ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            _ = _catalog!.Accept(Guid.NewGuid(), subject, catalog);
            return View(catalog);
        }
        finally { _refresh.Release(); }
    }

    public async Task<ExtensionApplyAccepted> ApplyAsync(Guid operationId, string subject, ExtensionApplyCommand request,
        CancellationToken clientCancellation)
    {
        _lease.VerifyHeld(_instance); ArgumentNullException.ThrowIfNull(request);
        if (_lease.DebugExtensions is { } simulation)
            return _lease.PublishExecution(() => simulation.Apply(operationId, subject, request, new HostSettingsStore(_database).Read()),
                clientCancellation);
        _lease.RequireReal();
#if NEXUS_FAST_BUILD
        if (_runtime.OwnsDevelopment(request.ExtensionId)) throw new ExtensionApplyException("fast_extension_payload_managed");
#endif
        var action = request.Action switch
        {
            ExtensionApplyAction.Install => PayloadAction.Install, ExtensionApplyAction.Upgrade => PayloadAction.Upgrade,
            ExtensionApplyAction.Remove => PayloadAction.Remove, _ => throw new ArgumentException("extension_apply_selection_invalid")
        };
        var frozen = new ExtensionApplyRequest(action, request.ExtensionId, request.ExpectedInstalledRevision,
            request.ExpectedSettingsRevision, request.Catalog, request.Candidate);
        if (_installs.Replay(frozen.Identity(operationId, subject)) is { } replay) return replay;
        if (action == PayloadAction.Remove) RequireRunning(); else RequireAvailable();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(clientCancellation, _stopping.Token);
        await _applyAndCleanup.WaitAsync(cancellation.Token).ConfigureAwait(false);
        try
        {
            await _installs.RunAsync(operationId, subject, frozen, cancellation.Token).ConfigureAwait(false);
            return new(operationId, operationId, "completed");
        }
        finally { _applyAndCleanup.Release(); }
    }

    public async Task StopAsync(TimeSpan timeout)
    {
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromSeconds(120)) throw new ArgumentOutOfRangeException(nameof(timeout));
        _stopping.Cancel();
        await _intake.WaitStoppedAsync().WaitAsync(timeout).ConfigureAwait(false);
        if (!await _refresh.WaitAsync(timeout).ConfigureAwait(false)) throw new TimeoutException("extension_refresh_stop_pending");
        _refresh.Release();
    }

    private void RequireAvailable()
    {
        RequireRunning();
        if (!HasReleaseTrust) throw new IOException("extension_release_trust_unprovisioned");
    }
    private void RequireRunning()
    {
        _lease.VerifyHeld(_instance);
        if (_stopping.IsCancellationRequested) throw new IOException("extension_package_service_stopping");
    }
    private static ExtensionCatalogView View(VerifiedExtensionCatalog value) => new(value.Identity, value.PublishedAt, value.Entries);
    public async ValueTask DisposeAsync()
    {
        try { await StopAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false); }
        finally { _transport?.Dispose(); }
    }
}

internal static class ExtensionReceiptFiles
{
    private static RuntimeFilePayloads Packages(RuntimeInstance instance) =>
        new(Path.Combine(instance.RuntimeRoot, "extensions", ".receipts"), ".zip");

    internal static string PackagePath(RuntimeInstance instance, BlobReference reference) => Packages(instance).PathFor(reference);

    internal static FileStream? OpenPackage(RuntimeInstance instance, BlobReference reference) => Packages(instance).TryOpen(reference, true);

    internal static void SavePackage(RuntimeInstance instance, Stream source, BlobReference reference, CancellationToken cancellation) =>
        Packages(instance).Save(source, reference.SizeBytes, reference, cancellation);
}

internal static class ExtensionUpgradeSource
{
    // Versions admitted by the release schema have canonical numeric components.
    internal static bool IsNewer(string candidate, string installed)
    {
        var left = candidate.Split(['.', '-']);
        var right = installed.Split(['.', '-']);
        for (var index = 0; index < 3; index++)
        {
            var order = NumberOrder(left[index], right[index]);
            if (order != 0) return order > 0;
        }
        if (left.Length == 3 || right.Length == 3) return left.Length < right.Length;
        var stage = StringComparer.Ordinal.Compare(left[3], right[3]);
        return stage != 0 ? stage > 0 : NumberOrder(left[4], right[4]) > 0;

        static int NumberOrder(string first, string second) => first.Length != second.Length
            ? first.Length.CompareTo(second.Length) : StringComparer.Ordinal.Compare(first, second);
    }

    internal static bool AllowsSameVersion(ExtensionStoreChannel? candidate, ExtensionStoreChannel? original) =>
        candidate == ExtensionStoreChannel.Develop || original == ExtensionStoreChannel.Develop;

}
