using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage.Notifications;

[SupportedOSPlatform("windows")]
internal sealed class NotificationPlanAccess : IDisposable
{
    [ThreadStatic] private static NotificationPlanAccess? _current;
    private readonly NotificationPlanAccess? _previous = _current;
    private readonly NotificationPlanAccess _bufferOwner;
    private readonly RuntimeInstance _instance;
    private readonly string _databasePath;
    private readonly NotificationPlanSegmentStore _store;
    private readonly SqliteTransaction? _snapshot;
    private readonly Dictionary<NotificationPlanSegmentReference, HeldNotificationPlanSegment> _segments = [];
    private int _bufferedSegmentBytes;
    private NotificationPlanLease? _directory;
    private Dictionary<BlobReference, NotificationPlanLocation>? _active;
    private bool _disposed;

    private NotificationPlanAccess(RuntimeInstance instance, ContractReader contracts, string databasePath,
        SqliteTransaction? snapshot = null)
    {
        _instance = instance;
        _bufferOwner = _previous is { } previous && previous._instance == instance ? previous._bufferOwner : this;
        _databasePath = databasePath;
        _store = new(instance, contracts);
        _snapshot = snapshot;
        _current = this;
    }

    internal string DatabasePath => _databasePath;
    internal NotificationPlanDraft? Draft { get; set; }

    internal static NotificationPlanAccess Open(RuntimeInstance instance, ContractReader contracts, string databasePath) =>
        new(instance, contracts, databasePath);

    // The caller owns this transaction for the entire plan access scope.
    internal static NotificationPlanAccess OpenSnapshot(RuntimeInstance instance, ContractReader contracts, SqliteTransaction snapshot) =>
        new(instance, contracts, SnapshotConnection(snapshot).DataSource, snapshot);

    internal bool UsesSnapshot(SqliteTransaction snapshot) => ReferenceEquals(_snapshot, snapshot);

    internal static NotificationPlanAccess? Current(RuntimeInstance instance) =>
        _current is { _disposed: false } current && current._instance == instance ? current : null;

    internal IReadOnlyDictionary<BlobReference, NotificationPlanLocation> Locations =>
        _active ?? throw new IOException("notification_plan_snapshot_missing");

    internal void ProtectActive(SqliteConnection connection, SqliteTransaction transaction, NotificationPlanCache? cache = null)
    {
        var next = NotificationPlanRows.ReadActive(connection, transaction);
        if (cache is not null && _directory is null)
            _directory = new(cache.HoldDirectory(_store.DirectoryPath).Dispose);
        foreach (var group in next.GroupBy(item => item.Value.Segment))
        {
            var segment = OpenSegment(group.Key, cache);
            foreach (var (reference, location) in group)
                RequireMember(segment, reference, location);
            if (segment.Members.Count != group.Count()) throw new IOException("notification_plan_segment_coverage_unbound");
        }
        _active = next;
    }

    internal void RetainActive(NotificationPlanCache cache) =>
        cache.Refresh(Locations.Values.Select(location => location.Segment).ToHashSet(), _segments);

    internal VerifiedNotificationPlanSegment Seal(IEnumerable<NotificationPlanRecord> records,
        out NotificationPlanSegmentReference reference)
    {
        var verified = _store.PersistAndHold(records, out reference, _directory);
        if (!_segments.TryGetValue(reference, out var existing)) return HoldVerified(reference, verified);
        verified.Dispose();
        return existing.Segment;
    }

    internal ReadOnlyMemory<byte> Read(BlobReference reference, List<IDisposable>? held = null)
    {
        if (held is null && Draft?.TryRead(reference, out var pending) == true) return pending.Bytes;
        var location = Locate(reference);
        var segment = OpenSegment(location.Segment);
        RequireMember(segment, reference, location);
        held?.Add(segment.Retain());
        return segment.Read(reference);
    }

    internal bool Retains(BlobReference reference)
    {
        if (Draft?.TryRead(reference, out _) == true) return true;
        return _active?.TryGetValue(reference, out var location) == true && _segments.ContainsKey(location.Segment);
    }

    internal static IDisposable Hold(RuntimeInstance instance, ContractReader contracts, BlobReference reference)
    {
        NotificationCatalogCodec.RequirePlan(reference);
        using var localAccess = Current(instance) is null ? Open(instance, contracts, DatabaseLayout.RuntimePath(instance)) : null;
        var access = Current(instance)!;
        var location = access.Locate(reference);
        var held = access.OpenSegment(location.Segment);
        RequireMember(held, reference, location);
        return held.Retain();
    }

    private NotificationPlanLocation Locate(BlobReference reference)
    {
        if (_active is not null)
            return _active.TryGetValue(reference, out var location) ? location : throw Missing();
        if (_snapshot is not null)
            return NotificationPlanRows.Locate(SnapshotConnection(_snapshot), _snapshot, reference) ?? throw Missing();
        using var connection = DatabaseConnections.Open(_databasePath, readOnly: true,
            domains: DatabaseDomain.Runtime | DatabaseDomain.Notifications);
        return NotificationPlanRows.Locate(connection, null, reference) ?? throw Missing();
    }

    private VerifiedNotificationPlanSegment OpenSegment(NotificationPlanSegmentReference reference, NotificationPlanCache? cache = null)
    {
        if (_segments.TryGetValue(reference, out var existing)) return existing.Segment;
        if (_snapshot is not null && _previous is { } parent && parent._instance == _instance &&
            parent._segments.TryGetValue(reference, out var inherited))
        {
            _segments.Add(reference, new(inherited.Segment, inherited.Segment.Retain()));
            return inherited.Segment;
        }
        if (cache?.Borrow(reference) is { } borrowed)
        {
            _segments.Add(reference, borrowed);
            return borrowed.Segment;
        }
        var segment = _store.OpenInNamespace(reference,
            _directory ??= new(StableDirectoryLease.Acquire(_store.DirectoryPath).Dispose));
        return HoldVerified(reference, segment);
    }

    private VerifiedNotificationPlanSegment HoldVerified(NotificationPlanSegmentReference reference, VerifiedNotificationPlanSegment segment)
    {
        if (reference.SizeBytes <= NotificationPlanSegment.MaximumSize - _bufferOwner._bufferedSegmentBytes)
            _bufferOwner._bufferedSegmentBytes += reference.SizeBytes;
        else
            segment.ReleaseReadBuffer();
        _segments.Add(reference, new(segment, segment));
        return segment;
    }

    private static void RequireMember(VerifiedNotificationPlanSegment segment, BlobReference reference, NotificationPlanLocation location)
    {
        if (!segment.Members.TryGetValue(reference, out var left) || left.Start.IsFromEnd || left.Start.Value != location.Offset)
            throw new IOException("notification_plan_location_unbound");
    }

    private static IOException Missing() => new("notification_plan_member_missing");

    private static SqliteConnection SnapshotConnection(SqliteTransaction snapshot) =>
        snapshot.Connection ?? throw new IOException("notification_plan_snapshot_missing");

    public void Dispose()
    {
        if (_disposed) return;
        if (!ReferenceEquals(_current, this)) throw new InvalidOperationException("notification_plan_scope_order");
        _disposed = true;
        _current = _previous;
        try { foreach (var segment in _segments.Values) segment.Protection.Dispose(); }
        finally { _directory?.Dispose(); }
    }
}

internal sealed record HeldNotificationPlanSegment(VerifiedNotificationPlanSegment Segment, IDisposable Protection);

// Access is serialized by the publication proof. Borrowers keep their own physical protection after eviction.
internal sealed class NotificationPlanCache : IDisposable
{
    private const int MaximumRetainedSegments = 128;
    private readonly Dictionary<NotificationPlanSegmentReference, HeldNotificationPlanSegment> _segments = [];
    private NotificationPlanLease? _directory;
    private string? _directoryPath;

    internal HeldNotificationPlanSegment? Borrow(NotificationPlanSegmentReference reference) =>
        _segments.TryGetValue(reference, out var known) ? Retain(known.Segment) : null;

    internal IDisposable HoldDirectory(string directoryPath)
    {
        if (_directory is null)
        {
            _directory = new(StableDirectoryLease.Acquire(directoryPath).Dispose);
            _directoryPath = directoryPath;
        }
        if (_directoryPath != directoryPath) throw new IOException("notification_plan_namespace_unbound");
        return _directory.Retain();
    }

    internal void Refresh(IReadOnlySet<NotificationPlanSegmentReference> active,
        IReadOnlyDictionary<NotificationPlanSegmentReference, HeldNotificationPlanSegment> verified)
    {
        foreach (var retired in _segments.Keys.Where(reference => !active.Contains(reference)).ToArray())
        {
            _segments[retired].Protection.Dispose();
            _segments.Remove(retired);
        }
        foreach (var reference in active)
        {
            if (_segments.Count == MaximumRetainedSegments) break;
            if (_segments.ContainsKey(reference)) continue;
            var segment = verified[reference].Segment;
            segment.ReleaseReadBuffer();
            _segments.Add(reference, Retain(segment));
        }
    }

    private static HeldNotificationPlanSegment Retain(VerifiedNotificationPlanSegment segment) => new(segment, segment.Retain());

    public void Dispose()
    {
        foreach (var retained in _segments.Values) retained.Protection.Dispose();
        _segments.Clear();
        _directory?.Dispose();
        _directory = null;
        _directoryPath = null;
    }
}
