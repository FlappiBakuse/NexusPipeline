using System.Diagnostics.CodeAnalysis;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;

namespace NexusPipeline.Platform.Storage.Notifications;

[SupportedOSPlatform("windows")]
internal sealed class NotificationPlanDraft(NotificationPlanAccess access)
{
    private readonly Dictionary<BlobReference, NotificationPlanRecord> _pending = [];
    private readonly Dictionary<BlobReference, NotificationPlanLocation> _replaced = [];
    private NotificationPlanSegmentReference? _segment;
    private VerifiedNotificationPlanSegment? _sealed;
    internal int WriteCount => _segment is null ? 0 : 1 + _pending.Count + _replaced.Count;

    internal BlobReference Persist(byte[] bytes)
    {
        if (_segment is not null) throw new InvalidOperationException("notification_plan_draft_sealed");
        var reference = NotificationPlanSegment.ReferenceFor(bytes);
        if (!access.Locations.ContainsKey(reference)) _pending.TryAdd(reference, new(reference, bytes));
        return reference;
    }

    internal bool TryRead(BlobReference reference, [NotNullWhen(true)] out NotificationPlanRecord? record) =>
        _pending.TryGetValue(reference, out record);

    internal void Seal()
    {
        var records = _pending.Values.ToList();
        if (records.Count == 0) throw new IOException("notification_plan_draft_empty");
        const int minimumCompactedMembers = 16;
        var small = access.Locations.Where(item => item.Value.Segment.MemberCount < minimumCompactedMembers)
            .GroupBy(item => item.Value.Segment)
            .OrderBy(group => group.Key.MemberCount).ThenBy(group => group.Key.Sha256, StringComparer.Ordinal).ToArray();
        if (small.Length >= 12)
        {
            var selected = new List<KeyValuePair<BlobReference, NotificationPlanLocation>>();
            var bytes = records.Sum(record => record.Bytes.Length + 36) + 32;
            foreach (var group in small)
            {
                var addedBytes = group.Sum(item => item.Key.SizeBytes + 36);
                if (records.Count + selected.Count + group.Count() > NotificationPlanSegment.MaximumMembers ||
                    bytes + addedBytes > NotificationPlanSegment.MaximumSize) continue;
                selected.AddRange(group);
                bytes += checked((int)addedBytes);
            }
            if (records.Count + selected.Count >= minimumCompactedMembers)
            {
                foreach (var (reference, location) in selected)
                {
                    records.Add(new(reference, access.Read(reference)));
                    _replaced.Add(reference, location);
                }
            }
        }
        _sealed = access.Seal(records, out var segment);
        _segment = segment;
    }

    internal void Register(SqliteConnection connection, SqliteTransaction transaction)
    {
        if (_segment is null || _sealed is null) throw new IOException("notification_plan_draft_unsealed");
        NotificationPlanRows.AddSegment(connection, transaction, _segment, _sealed.Members, _replaced);
    }
}
