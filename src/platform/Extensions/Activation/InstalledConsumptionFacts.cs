using System.Runtime.Versioning;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
internal sealed class InstalledConsumptionFacts(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
    ContractReader contracts, PayloadApplyRoots roots, BlobReference plan, BlobReference source, BlobReference physical,
    Guid journal, Guid activation, string extension, bool existingInstallation) : IAsyncDisposable
{
    private readonly object _gate = new();
    private InstallationReadLease? _evidence;
    private bool _disposed;
#if NEXUS_FAST_BUILD
    internal FastExtensionPayload? Development { get; set; }
#endif

    internal void PublishCurrent(ResourceLeaseManager resources, RecoveryIndex recovery) =>
        ExtensionProjectionPublication.PublishIfDirty(instance, database, lease, contracts, roots, resources, recovery);

    internal InstallationReadLease? OpenReadLease()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
#if NEXUS_FAST_BUILD
            if (Development is not null) return null;
#endif
            return InstallationReadLease.TryAcquire(instance, database, lease, contracts, roots, journal, ReadCurrent);
        }
    }

    internal InstallationReadLease? BorrowReadLease()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
#if NEXUS_FAST_BUILD
            if (Development is not null) return null;
#endif
            return _evidence ??= InstallationReadLease.TryAcquire(instance, database, lease, contracts, roots, journal, ReadCurrent);
        }
    }

    internal void RequireCurrent()
    {
        lock (_gate)
        {
#if NEXUS_FAST_BUILD
            if (Development is { } payload)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                lease.VerifyHeld(instance);
                if ((lease.IsSimulation && !DebugExtensionFixtures.MayActivate(extension)) || !payload.Enabled(database)) throw Unavailable();
                return;
            }
#endif
            var held = BorrowReadLease();
            if (held is null) _ = ReadCurrent();
            else held.RequireCurrent();
        }
    }

    private BoundExtensionPayload ReadCurrent()
    {
        lease.VerifyHeld(instance);
        var bound = new ExtensionPayloadBinding(instance, database, contracts, roots).Read(journal, plan);
        if (bound.Registered.Phase != JournalPhase.Committed || bound.Commit is not { } commit ||
            bound.Footprint is not { IsInstalled: true } footprint || commit.Source != source ||
            commit.PhysicalResult != physical || !existingInstallation &&
            (commit.ActivationId != activation || commit.ActivationState != "published" || !commit.DesiredEnabled)) throw Unavailable();
        var expected = ExtensionPayloadBinding.DerivedInstallation(bound.Plan, commit, footprint);
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        if (ExtensionInstalledRows.ReadCurrentMetadata(connection, transaction, extension) != expected ||
            HostSettingsRows.ReadCurrent(connection, transaction).Values.Extensions
                .SingleOrDefault(item => item.ExtensionId == extension)?.Enabled != true) throw Unavailable();
        transaction.Commit();
        return bound;
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_disposed) return ValueTask.CompletedTask;
            _disposed = true; _evidence?.Dispose(); _evidence = null;
            return ValueTask.CompletedTask;
        }
    }

    private static IOException Unavailable() => new("extension_installation_consumption_unavailable");
}
