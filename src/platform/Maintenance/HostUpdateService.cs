using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Maintenance;

[SupportedOSPlatform("windows")]
internal sealed class HostUpdateService : IAsyncDisposable
{
#if NEXUS_FAST_BUILD
    internal static bool ProductUpdatesAvailable => false;
#else
    internal static bool ProductUpdatesAvailable => true;
#endif
    internal const string ProductUpdatesUnavailable = "fast_product_updates_unavailable";
    internal const string SimulationInstallUnavailable = "debug_update_install_unavailable";
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly InstanceLease _lease;
    private readonly ResourceLeaseManager _resources;
    private readonly ContractReader _contracts;
    private readonly PayloadApplyRoots _roots;
    private readonly UpdateFeedStore? _feeds;
    private readonly UpdateFeedVerifier? _verifier;
    private readonly UpdateHttpTransport? _transport;
    private readonly Func<string?> _readSourceRoot;
    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<HostUpdateChannel, HostUpdateFeed>? _simulationFeeds;
    internal bool HasReleaseTrust => _feeds is not null;
    internal bool IsSimulation => _simulationFeeds is not null;

    internal HostUpdateService(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ResourceLeaseManager resources, ContractReader contracts, PayloadApplyRoots roots,
        UpdateReleaseTrust? trust, Func<HttpClient> createClient, Func<string?>? readSourceRoot)
    {
        lease.VerifyHeld(instance);
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot)
            throw new IOException("maintenance_service_unbound");
        _readSourceRoot = readSourceRoot ?? (() => null);
        _instance = instance; _database = database; _lease = lease; _resources = resources; _contracts = contracts; _roots = roots;
        if (lease.IsSimulation) _simulationFeeds = new();
        if (ProductUpdatesAvailable && trust is not null)
        {
            _verifier = new(trust.Policy);
            _feeds = new(instance, database, lease, resources, contracts, _verifier);
#if NEXUS_TEST_HOST
            createClient = HostUpdateTrust.FixtureTransport(createClient);
#endif
            _transport = new(trust.Policy, createClient);
        }
    }

    internal HostUpdateFeed? ReadCached(HostUpdateChannel channel)
    {
        if (_simulationFeeds is { } feeds) { RequireRunning(); return feeds.GetValueOrDefault(channel); }
        RequireAvailable(); return _feeds!.ReadCached(channel)?.Feed;
    }

    internal async Task<HostUpdateFeed> RefreshAsync(string subject, HostUpdateChannel channel, CancellationToken cancellation)
    {
        if (subject is not { Length: >= 1 and <= 256 } || subject.Any(char.IsControl) || !Enum.IsDefined(channel))
            throw new ArgumentException("maintenance_feed_request_invalid");
        if (_simulationFeeds is { } feeds)
        {
            RequireRunning(); cancellation.ThrowIfCancellationRequested();
            return feeds.GetOrAdd(channel, CreateSimulationFeed);
        }
        RequireAvailable();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _stopping.Token);
        await _serial.WaitAsync(linked.Token);
        try
        {
            RequireAvailable();
            var feed = await _transport!.Feed(channel, _verifier!, linked.Token, _readSourceRoot());
            linked.Token.ThrowIfCancellationRequested();
            return _feeds!.Accept(Guid.NewGuid(), subject, feed).Feed;
        }
        finally { _serial.Release(); }
    }

    internal async Task<HostUpdateOperation> PrepareAsync(HostUpdateRequest request, CancellationToken cancellation,
        Action<long, long>? received)
    {
        if (IsSimulation) throw new IOException(SimulationInstallUnavailable);
        RequireAvailable();
        var identity = UpdateOperations.Identity(request);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _stopping.Token);
        await _serial.WaitAsync(linked.Token);
        try
        {
            RequireAvailable();
            var operations = new UpdateOperations(_database);
            if (operations.Existing(identity) is { } existing) return existing;
            using var root = _resources.TryAcquire(request.OperationId, UpdateFeedStore.ReadClaims).Lease
                ?? throw new IOException("maintenance_preparation_unavailable");
            var accepted = _feeds!.RequireRelease(root, request.Feed, request.HostVersion);
            var artifact = accepted.Release.Artifact;
            using var download = await OwnedDownloadStaging.Receive(_instance, _lease, _resources,
                "host-update-" + request.OperationId.ToString("N"), artifact.SizeBytes, artifact.Sha256,
                "maintenance_download_staging_unbound", "maintenance_download_cleanup_pending",
                (destination, token) => _transport!.Artifact(artifact, destination, token, received), linked.Token);
            using var input = download.OpenRead();
            var update = HostPayloadExchange.Stage(_instance, _roots.HostPayloadRoot, _contracts, _verifier!.PayloadProfile,
                request, accepted.Feed, accepted.Release, input, linked.Token);
            try
            {
                linked.Token.ThrowIfCancellationRequested();
                return operations.Accept(identity, update);
            }
            catch
            {
                HostPayloadExchange.Discard(_roots.HostPayloadRoot, update);
                throw;
            }
        }
        finally { _serial.Release(); }
    }

    private void RequireAvailable()
    {
        if (!ProductUpdatesAvailable) throw new IOException(ProductUpdatesUnavailable);
        RequireRunning();
        if (_feeds is null) throw new IOException("maintenance_release_trust_unavailable");
    }

    private void RequireRunning()
    {
        _lease.VerifyHeld(_instance);
        if (_stopping.IsCancellationRequested) throw new IOException("maintenance_service_stopping");
    }

    private HostUpdateFeed CreateSimulationFeed(HostUpdateChannel channel)
    {
        var current = UpdateReleaseTrust.CurrentVersion;
        var version = Version.Parse(current.Split('-')[0]);
        var preview = channel == HostUpdateChannel.Prerelease;
        var latest = preview ? FormattableString.Invariant($"{version.Major}.{version.Minor}.{version.Build + 1}-beta.1") : current;
        var generation = _lease.StartupGeneration;
        string Digest(string subject) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{generation:D}/{channel}/{subject}")));
        const string origin = "https://updates.example.invalid/";
        var artifact = new HostUpdateArtifact(origin + "host-preview.zip", 1024, Digest("artifact"));
        var store = new UpdateStoreBinding(preview ? ExtensionStoreChannel.Develop : ExtensionStoreChannel.Stable,
            generation, 1, origin + "catalog.json", Digest("catalog"), origin + "catalog.sig");
        var release = new HostUpdateRelease(latest, current, artifact, Digest("payload"), DateTimeOffset.UtcNow, store, 1, 1)
        {
            ReleaseNotes = preview ? "Offline preview. This release demonstrates the update details and release notes for the next Host version." : null
        };
        return new(new(channel, 1, Digest("feed")), [release]);
    }

    public async ValueTask DisposeAsync()
    {
        _stopping.Cancel();
        if (!await _serial.WaitAsync(TimeSpan.FromSeconds(30))) throw new IOException("maintenance_transfer_stop_pending");
        _serial.Release(); _serial.Dispose(); _stopping.Dispose();
    }
}
