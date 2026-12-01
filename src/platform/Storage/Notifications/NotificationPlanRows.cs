using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage.Notifications;

internal sealed record NotificationPlanLocation(NotificationPlanSegmentReference Segment, int Offset);

internal static class NotificationPlanRows
{
    private static void RequireNoTriggers(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT EXISTS(SELECT 1 FROM notifications.sqlite_schema
                WHERE type='trigger' AND instr(lower(sql),'notification_plan_')>0);
            """);
        if ((long)command.ExecuteScalar()! != 0) throw new IOException("notification_plan_triggers_unbound");
    }

    internal static NotificationPlanLocation? Locate(SqliteConnection connection, SqliteTransaction? transaction, BlobReference reference)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT m.size_bytes,m.byte_offset,s.sha256,s.size_bytes,s.member_count
            FROM notifications.notification_plan_members m
            JOIN notifications.notification_plan_segments s ON s.sha256=m.segment_sha256
            WHERE m.sha256=$0;
            """, reference.Sha256);
        using var row = command.ExecuteReader();
        if (!row.Read()) return null;
        var segment = new NotificationPlanSegmentReference(row.GetString(2), row.GetInt32(3), row.GetInt32(4));
        NotificationPlanSegment.RequireReference(segment);
        var offset = row.GetInt32(1);
        if (row.GetInt64(0) != reference.SizeBytes || offset < 68 || offset + reference.SizeBytes > segment.SizeBytes)
            throw new IOException("notification_plan_location_unbound");
        return new(segment, offset);
    }

    internal static Dictionary<BlobReference, NotificationPlanLocation> ReadActive(SqliteConnection connection, SqliteTransaction transaction)
    {
        RequireNoTriggers(connection, transaction);
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT m.sha256,m.size_bytes,m.byte_offset,s.sha256,s.size_bytes,s.member_count
            FROM notifications.notification_plan_members m
            LEFT JOIN notifications.notification_plan_segments s ON s.sha256=m.segment_sha256;
            """);
        using var row = command.ExecuteReader();
        var entries = new Dictionary<BlobReference, NotificationPlanLocation>();
        var segments = new Dictionary<string, NotificationPlanSegmentReference>(StringComparer.Ordinal);
        while (row.Read())
        {
            var digest = row.GetString(0);
            if (!FileEffectRows.IsDigest(digest) || row.IsDBNull(3)) throw new IOException("notification_plan_location_unbound");
            var segmentDigest = row.GetString(3);
            if (!segments.TryGetValue(segmentDigest, out var segment))
            {
                segment = new(segmentDigest, row.GetInt32(4), row.GetInt32(5));
                NotificationPlanSegment.RequireReference(segment);
                segments.Add(segmentDigest, segment);
            }
            var record = new BlobReference($"blobs/plans/{digest}.json", row.GetInt64(1), digest);
            if (!entries.TryAdd(record, new NotificationPlanLocation(segment, row.GetInt32(2))))
                throw new IOException("notification_plan_location_conflict");
        }
        return entries;
    }

    internal static void AddSegment(SqliteConnection connection, SqliteTransaction transaction,
        NotificationPlanSegmentReference segment, IReadOnlyDictionary<BlobReference, Range> members,
        IReadOnlyDictionary<BlobReference, NotificationPlanLocation>? previous = null)
    {
        RequireNoTriggers(connection, transaction);
        NotificationPlanSegment.RequireReference(segment);
        if (members.Count != segment.MemberCount) throw new IOException("notification_plan_segment_coverage_unbound");
        Execute(connection, transaction, """
            INSERT INTO notifications.notification_plan_segments(sha256,size_bytes,member_count) VALUES($0,$1,$2)
            ON CONFLICT(sha256) DO NOTHING;
            """, segment.Sha256, segment.SizeBytes, segment.MemberCount);
        using (var command = DatabaseConnections.Command(connection, transaction, """
            SELECT 1 FROM notifications.notification_plan_segments WHERE sha256=$0 AND size_bytes=$1 AND member_count=$2;
            """, segment.Sha256, segment.SizeBytes, segment.MemberCount))
            if (command.ExecuteScalar() is null) throw new IOException("notification_plan_segment_identity_unbound");

        foreach (var (reference, range) in members)
        {
            var (offset, length) = range.GetOffsetAndLength(segment.SizeBytes);
            if (reference.SizeBytes != length) throw new IOException("notification_plan_location_unbound");
            if (previous is not null && previous.TryGetValue(reference, out var old))
            {
                if (Execute(connection, transaction, """
                    UPDATE notifications.notification_plan_members SET segment_sha256=$2,byte_offset=$3
                    WHERE sha256=$0 AND size_bytes=$1 AND segment_sha256=$4 AND byte_offset=$5;
                    """, reference.Sha256, length, segment.Sha256, offset, old.Segment.Sha256, old.Offset) != 1)
                    throw new IOException("notification_plan_location_conflict");
            }
            else if (Execute(connection, transaction, """
                INSERT INTO notifications.notification_plan_members(sha256,size_bytes,segment_sha256,byte_offset) VALUES($0,$1,$2,$3)
                ON CONFLICT(sha256) DO NOTHING;
                """, reference.Sha256, length, segment.Sha256, offset) != 1)
                throw new IOException("notification_plan_location_conflict");
        }
    }

    private static int Execute(SqliteConnection connection, SqliteTransaction transaction, string sql, params object[] values)
    {
        using var command = DatabaseConnections.Command(connection, transaction, sql, values);
        return command.ExecuteNonQuery();
    }
}
