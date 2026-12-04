using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage.Notifications;

internal readonly record struct NotificationProjectionVersion(long DataVersion)
{
    // The counter belongs to the pooled, read-only native connection.
    private sealed record Verified(NotificationProjectionVersion Version);
    private static readonly ConditionalWeakTable<SQLitePCL.sqlite3, Verified> VerifiedVersions = new();

    internal static NotificationProjectionVersion Read(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        using var command = DatabaseConnections.Command(connection, transaction, "PRAGMA data_version;");
        return new((long)command.ExecuteScalar()!);
    }

    internal bool IsVerified(SqliteConnection connection) =>
        VerifiedVersions.TryGetValue(connection.Handle!, out var saved) && saved.Version == this;

    internal void RecordIfCurrent(SqliteConnection connection)
    {
        if (this != Read(connection)) return;
        VerifiedVersions.AddOrUpdate(connection.Handle!, new(this));
    }
}
