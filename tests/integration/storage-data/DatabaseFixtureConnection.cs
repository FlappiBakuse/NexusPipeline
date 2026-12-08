using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.TestFixtures;

internal static class DatabaseFixtureConnection
{
    internal static SqliteConnection Open(string value)
    {
        var settings = new SqliteConnectionStringBuilder(value);
        var path = settings.DataSource;
        if (path.StartsWith("\\\\?\\UNC\\", StringComparison.Ordinal)) path = "\\\\" + path[8..];
        else if (path.StartsWith("\\\\?\\", StringComparison.Ordinal)) path = path[4..];
        if (Path.IsPathFullyQualified(path)) settings.DataSource = new Uri(Path.GetFullPath(path)).AbsoluteUri;
        return new SqliteConnection(settings.ToString());
    }
}
