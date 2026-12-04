using Microsoft.Data.Sqlite;

namespace NexusPipeline.Platform.Storage.Sqlite;

internal readonly record struct DatabaseVersion(long Runtime, long Automation, long Configuration, long Records,
    long Notifications, long Extensions, long System, long Content)
{
    internal static DatabaseVersion Read(NexusStateDatabase database, SqliteConnection? connection, DatabaseDomain domains,
        SqliteTransaction? transaction = null)
    {
        using var version = connection is null ? null : DatabaseConnections.Command(connection, transaction, "PRAGMA data_version;");
        var dataVersion = (long?)version?.ExecuteScalar();
        long Version(DatabaseDomain domain)
        {
            if ((domains & domain) == 0) return 0;
            return dataVersion ?? database.DomainSequence(domain);
        }
        return new(Version(DatabaseDomain.Runtime), Version(DatabaseDomain.Automation), Version(DatabaseDomain.Configuration),
            Version(DatabaseDomain.Records), Version(DatabaseDomain.Notifications), Version(DatabaseDomain.Extensions),
            Version(DatabaseDomain.System), Version(DatabaseDomain.Content));
    }
}
