using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;

namespace NexusPipeline.Platform.Storage.Recovery;

internal sealed class HistoryReadScope : IDisposable
{
    [ThreadStatic] private static HistoryReadScope? _current;
    private readonly HistoryReadScope? _previous = _current;
    private readonly NexusStateDatabase _database;
    private readonly HistoryReadScope? _owner;
    private readonly bool _observeExternalCommits;
    private HistoryReadScope Owner => _owner ?? this;
    private readonly int _thread = Environment.CurrentManagedThreadId;
    private readonly DatabaseReadScope _reads;
    private SqliteConnection? _sql;
    private long? _snapshotVersion;
    private readonly Dictionary<Guid, RecoveryRegistrySnapshot> _snapshots = [];
    private DirectoryAttributeScope? _paths;
    private InstanceReadScope? _identity;
    private bool _reading;
    private bool _disposed;

    internal HistoryReadScope(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, bool observeExternalCommits)
    {
        _database = database;
        _observeExternalCommits = observeExternalCommits;
        if (_previous is { } prior && ReferenceEquals(prior._database, database)) _owner = prior.Owner;
        _reads = DatabaseReadScope.Hold(database.DatabasePath);
        try
        {
            _paths = DirectoryAttributeScope.Hold(instance);
            _identity = InstanceReadScope.Hold(instance, contracts);
            _current = this;
        }
        catch { Release(); throw; }
    }

    internal static T ReadDatabase<T>(NexusStateDatabase database, Func<SqliteConnection, SqliteTransaction, T> read,
        DatabaseDomain domains)
    {
        if (_current is { } current && ReferenceEquals(current._database, database) && !current.Owner._reading)
        {
            var scope = current.Owner;
            _ = DatabaseReadScope.ProtectedPath(database.DatabasePath);
            RequireSql(scope);
            scope._reading = true;
            try { return ReadInside(scope._sql!, read); }
            finally { scope._reading = false; }
        }
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        return ReadInside(connection, read);
    }

    internal static string ReadPath(RuntimeInstance instance)
    {
        for (var scope = _current; scope is not null; scope = scope._previous)
        {
            var database = scope._database;
            if (database.InstanceId == instance.InstanceId &&
                StringComparer.OrdinalIgnoreCase.Equals(database.RuntimeRoot, instance.RuntimeRoot))
                return database.DatabasePath;
        }
        return DatabaseLayout.RuntimePath(instance);
    }

    internal static RecoveryRegistrySnapshot ReadSnapshot(NexusStateDatabase database, Guid? required,
        Func<SqliteConnection, SqliteTransaction, RecoveryRegistrySnapshot> read)
    {
        if (_current is not { } current || !ReferenceEquals(current._database, database) || current.Owner._reading)
            return ReadDatabase(database, read, global::NexusPipeline.Platform.Storage.Sqlite.DatabaseDomain.Runtime);
        var scope = current.Owner;
        _ = DatabaseReadScope.ProtectedPath(database.DatabasePath);
        RequireSql(scope);
        var version = ReadVersion(scope);
        if (version is null) return ReadDatabase(database, read, global::NexusPipeline.Platform.Storage.Sqlite.DatabaseDomain.Runtime);
        if (scope._snapshotVersion != version) { scope._snapshots.Clear(); scope._snapshotVersion = version; }
        var key = required ?? Guid.Empty;
        if (scope._snapshots.TryGetValue(key, out var saved)) return saved;
        var value = ReadDatabase(database, read, global::NexusPipeline.Platform.Storage.Sqlite.DatabaseDomain.Runtime);
        if (scope._snapshots.Count < 32 && ReadVersion(scope) == version)
            scope._snapshots.Add(key, value);
        return value;
    }

    private static long? ReadVersion(HistoryReadScope scope) => !scope._observeExternalCommits && scope._database.RuntimeLease is not null
        ? scope._database.ReadInstallationVersion(DatabaseDomain.Runtime)?.Runtime
        : (long)DatabaseConnections.Scalar(scope._sql!, "PRAGMA main.data_version;");

    private static void RequireSql(HistoryReadScope scope) =>
        scope._sql ??= DatabaseConnections.Open(scope._database.DatabasePath, readOnly: true, allowPooling: true);

    private static T ReadInside<T>(SqliteConnection connection, Func<SqliteConnection, SqliteTransaction, T> read)
    {
        using var transaction = DatabaseConnections.BeginRead(connection);
        var result = read(connection, transaction);
        transaction.Commit();
        return result;
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (_thread != Environment.CurrentManagedThreadId || !ReferenceEquals(_current, this))
            throw new InvalidOperationException("history_read_scope_order");
        _disposed = true; _current = _previous;
        _snapshots.Clear(); _snapshotVersion = null;
        try { _sql?.Dispose(); }
        finally { Release(); }
    }

    private void Release()
    {
        try { _identity?.Dispose(); }
        finally
        {
            try { _paths?.Dispose(); } finally { _reads.Dispose(); }
        }
    }
}
