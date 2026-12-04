using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Storage.Settings;

namespace NexusPipeline.Platform.Storage.Sqlite;

internal static class DatabaseConnections
{
    private sealed class ConnectionState
    {
        internal bool Initialized;
        internal RuntimeConfigStore? Config;
    }

    private static readonly ConditionalWeakTable<SQLitePCL.sqlite3, ConnectionState> States = new();

    internal static SqliteConnection Open(string path, bool readOnly = false, bool allowPooling = true)
    {
        using var timing = StartupProfile.Measure("database.open");
        var protectedPath = readOnly ? DatabaseReadScope.ProtectedPath(path) : null;
        var shared = allowPooling ? DatabaseConnectionPool.Borrow(path, readOnly: readOnly) : null;
        SqliteConnection? connection = null;
        try
        {
            var absolute = PhysicalPathPolicy.NormalizeWithoutLinks(shared?.Path ?? protectedPath ?? path);
            var uri = new Uri(absolute).AbsoluteUri;
            if (shared is { IsPooled: true }) uri += "?nexus_pool=" + shared.PoolIndex;
            connection = new(new SqliteConnectionStringBuilder
            {
                DataSource = uri,
                Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
                Cache = SqliteCacheMode.Private, Pooling = shared?.IsPooled ?? false,
                DefaultTimeout = 5
            }.ToString());
            connection.Open();
            Configure(connection, readOnly, shared?.CacheBudgetKiB ?? 8192);
            shared?.Attach(connection);
            return connection;
        }
        catch
        {
            try { connection?.Dispose(); }
            finally { shared?.Dispose(); }
            throw;
        }
    }

    internal static SqliteTransaction BeginRead(SqliteConnection connection)
    {
        var transaction = connection.BeginTransaction(deferred: true);
        try
        {
            using var command = Command(connection, transaction, "SELECT instance_id FROM state_identity WHERE singleton=1;");
            if (command.ExecuteScalar() is not string) throw new IOException("database_read_snapshot_unbound");
            return transaction;
        }
        catch { transaction.Dispose(); throw; }
    }

    internal static void Configure(SqliteConnection connection, bool readOnly, int cacheBudgetKiB = 8192)
    {
        var state = States.GetValue(connection.Handle!, _ => new());
        if (state.Initialized) return;
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA foreign_keys=ON; PRAGMA trusted_schema=OFF; PRAGMA temp_store=MEMORY; " +
            $"PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000; PRAGMA cache_size=-{cacheBudgetKiB};";
        command.ExecuteNonQuery();
        if (readOnly)
        {
            command.CommandText = "PRAGMA query_only=ON;";
            command.ExecuteNonQuery();
        }
        state.Initialized = true;
    }

    internal static RuntimeConfigStore Configuration(SqliteConnection connection, SqliteTransaction? transaction)
    {
        if (connection.Handle is not { } handle || !States.TryGetValue(handle, out var state))
            throw new IOException("config_database_unbound");
        if (state.Config is { } config) return config;
        var path = PhysicalPathPolicy.NormalizeSyntax(SQLitePCL.raw.sqlite3_db_filename(handle, "main").utf8_to_string()
            ?? throw new IOException("config_database_unbound"));
        var root = System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(path)!)!;
        using var command = Command(connection, transaction, "SELECT instance_id FROM state_identity WHERE singleton=1;");
        var id = Guid.Parse(command.ExecuteScalar() as string ?? throw new IOException("config_database_unbound"));
        return state.Config = new(new(id, root, default), watch: false);
    }

    internal static bool IsBound(SqliteConnection connection, string path)
    {
        var filename = SQLitePCL.raw.sqlite3_db_filename(connection.Handle!, "main").utf8_to_string();
        return filename is not null && StringComparer.OrdinalIgnoreCase.Equals(
            PhysicalPathPolicy.NormalizeSyntax(filename), PhysicalPathPolicy.NormalizeSyntax(path));
    }

    internal static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string sql, params object[] values)
    {
        var command = connection.CreateCommand(); command.Transaction = transaction; command.CommandText = sql;
        for (var index = 0; index < values.Length; index++) command.Parameters.AddWithValue("$" + index, values[index]);
        return command;
    }

    internal static object Scalar(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand(); command.CommandText = sql;
        return command.ExecuteScalar() ?? throw new IOException("Missing database metadata");
    }

    internal static void SetDurability(SqliteConnection connection, bool durable)
    {
        using var command = Command(connection, null, durable ? "PRAGMA synchronous=FULL;" : "PRAGMA synchronous=NORMAL;");
        command.ExecuteNonQuery();
    }

    internal static int Execute(SqliteConnection connection, SqliteTransaction transaction, string sql, params object?[] values)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        for (var index = 0; index < values.Length; index++)
            command.Parameters.AddWithValue("$" + index, values[index] is Guid id ? id.ToString("D") : values[index] ?? DBNull.Value);
        return command.ExecuteNonQuery();
    }

    internal static void RejectLinks(string path) => PhysicalPathPolicy.NormalizeWithoutLinks(path);
}
