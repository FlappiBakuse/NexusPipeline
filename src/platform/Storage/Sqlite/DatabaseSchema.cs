using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace NexusPipeline.Platform.Storage.Sqlite;

internal static class DatabaseSchema
{
    internal static string Sql { get; } = Load();
    internal static string Digest { get; } = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Sql)));
    private static readonly Lazy<CatalogEntry[]> Expected = new(CreateCatalog);

    private sealed record CatalogEntry(string Type, string Name, string Table, string? Sql);

    internal static string VerifyCatalog(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        if (!ReadCatalog(connection, transaction).SequenceEqual(Expected.Value))
            throw new IOException("unsupported_database_catalog");
        return Digest;
    }

    private static string Load()
    {
        using var stream = typeof(DatabaseSchema).Assembly.GetManifestResourceStream("Storage.nexus.sql")
            ?? throw new InvalidOperationException("state_database_schema_missing");
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false);
        return reader.ReadToEnd();
    }

    private static CatalogEntry[] CreateCatalog()
    {
        using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        connection.Open();
        using var create = DatabaseConnections.Command(connection, null, Sql);
        create.ExecuteNonQuery();
        return ReadCatalog(connection, null);
    }

    private static CatalogEntry[] ReadCatalog(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT type,name,tbl_name,sql FROM sqlite_schema ORDER BY type,name LIMIT 1025;");
        using var rows = command.ExecuteReader();
        var result = new List<CatalogEntry>();
        while (rows.Read())
        {
            if (result.Count >= 1024) throw new IOException("database_catalog_limit");
            result.Add(new(rows.GetString(0), rows.GetString(1), rows.GetString(2), rows.IsDBNull(3) ? null : rows.GetString(3)));
        }
        return result.ToArray();
    }
}
