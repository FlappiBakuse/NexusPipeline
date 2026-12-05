using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

internal sealed class InstallationReadLease : IDisposable
{
    private readonly RuntimeInstance _instance;
    private readonly InstanceLease _lease;
    private readonly ExtensionPayloadBinding _binding;
    private readonly DirectoryAttributeProtection _paths;
    private readonly List<IDisposable> _held = [];
    private BoundExtensionPayload _bound = null!;
    private IReadOnlyList<FileEffect> _effects = [];
    private ExtensionInstalledMetadata _expected = null!;
    private DatabaseValidationLease? _sql;
    private string? _catalogOperation;
    private bool _disposed;

    private InstallationReadLease(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ContractReader contracts, PayloadApplyRoots roots, DirectoryAttributeProtection paths)
    { _instance = instance; _lease = lease; _binding = new(instance, database, contracts, roots); _paths = paths; }

    [SupportedOSPlatform("windows")]
    internal static InstallationReadLease? TryAcquire(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ContractReader contracts, PayloadApplyRoots roots, Guid journal, Func<BoundExtensionPayload> read)
    {
        using var identity = InstanceReadScope.Hold(instance, contracts);
        using var reads = DatabaseReadScope.Hold(database.DatabasePath);
        DirectoryAttributeProtection? paths = DirectoryAttributeProtection.Acquire(instance);
        try
        {
            using var scope = DirectoryAttributeScope.Enter(paths);
            var result = new InstallationReadLease(instance, database, lease, contracts, roots, paths);
            paths = null;
            try
            {
                var bound = read();
                if (bound.Registered.Phase != JournalPhase.Committed || bound.Commit is null || bound.Footprint is not { IsInstalled: true } ||
                    !bound.Restoration.IsEmpty || bound.Registered.JournalId != journal) throw Invalid();
                result._paths.Include(new[] { bound.Footprint.TargetPath }.Concat(bound.Footprint.Payload.Snapshot.Entries
                    .Where(item => item.Kind == FileObjectKind.Directory)
                    .Select(item => Path.Combine(bound.Footprint.TargetPath, item.RelativePath))));
                var references = new List<BlobReference> { bound.PlanReference, bound.Plan.ExtensionSource!, bound.Commit.Footprint };
                references.AddRange(bound.Physical.Select(item => item.Intent.Artifact));
                if (bound.PreparationIntent is { } preparation) references.Add(preparation.Artifact);
                if (bound.CommitIntent is { } commit) references.Add(commit.Artifact);
                if (bound.Source.OriginalFootprint is { } previous) references.Add(previous);
                var blobs = new RuntimePayloadStore(instance, contracts);
                foreach (var reference in references.Distinct()) result._held.Add(blobs.OpenVerified(reference));
                // The parsed installation remains valid only while its exact journal and metadata bytes cannot change.
                result._bound = bound;
                result._effects = PayloadEffectCursor.ExpectedEffects(bound.Registered, bound.Plan, bound.History, bound.Physical, bound.Restoration);
                result._expected = ExtensionPayloadBinding.DerivedInstallation(bound.Plan, bound.Commit, bound.Footprint);
                result._sql = new(database, "installation.sql.validate", (global::NexusPipeline.Platform.Storage.Sqlite.DatabaseDomain)96);
                result.RequireCurrent();
                return result;
            }
            catch { result.Dispose(); throw; }
        }
        finally { paths?.Dispose(); }
    }

    internal IDisposable ProtectPaths()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return DirectoryAttributeScope.Enter(_paths);
    }

    internal BoundExtensionPayload ReadCurrent()
    {
        RequireCurrent();
        return _bound;
    }

    internal void RequireCurrent()
    {
        using var timing = StartupProfile.Measure("installation.revalidate");
        ObjectDisposedException.ThrowIf(_disposed, this);
        using var paths = DirectoryAttributeScope.Enter(_paths);
        _lease.VerifyHeld(_instance);
        _sql!.RequireInstallation((connection, transaction) =>
        {
            if (OperationStateRows.Read(connection, transaction, _instance.InstanceId, _bound.Latest.JournalId, default)?.HasSameBytes(_bound.Latest) != true)
                throw Invalid();
            var catalogOperation = _binding.RequireInside(connection, transaction, _bound, _effects);
            if (ExtensionInstalledRows.ReadCurrentMetadata(connection, transaction, _expected.ExtensionId) != _expected ||
                HostSettingsRows.ReadCurrent(connection, transaction).Values.Extensions
                    .SingleOrDefault(item => item.ExtensionId == _expected.ExtensionId)?.Enabled != true) throw Invalid();
            _catalogOperation = catalogOperation;
        }, (connection, transaction) =>
            _binding.RequireInstalledRuntime(connection, transaction, _bound, _effects, _catalogOperation));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { for (var index = _held.Count - 1; index >= 0; index--) _held[index].Dispose(); }
        finally
        {
            _held.Clear();
            try { _sql?.Dispose(); }
            finally { _paths.Dispose(); }
        }
    }

    private static IOException Invalid() => new("extension_installation_consumption_unavailable");
}
