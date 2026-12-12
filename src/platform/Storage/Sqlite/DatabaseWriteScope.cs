using Microsoft.Data.Sqlite;

namespace NexusPipeline.Platform.Storage.Sqlite;

internal sealed class DatabaseWriteScope : IDisposable
{
    [ThreadStatic] private static DatabaseWriteScope? _current;
    private readonly DatabaseWriteScope? _previous = _current;
    private readonly string _path;
    private readonly int _thread = Environment.CurrentManagedThreadId;
    private StableDirectoryLease? _directory;
    private FileStream? _file;
    private PhysicalObjectIdentity? _identity;
    private SqliteConnection? _connection;
    private bool _disposed;

    internal DatabaseWriteScope(string path)
    { _path = PhysicalPathPolicy.NormalizeSyntax(path); _current = this; }

    internal static SqliteConnection? Borrow(string path)
    {
        if (_current is not { } scope || !StringComparer.OrdinalIgnoreCase.Equals(scope._path, path)) return null;
        PhysicalPathPolicy.NormalizeWithoutLinks(path);
        if (scope._connection is null)
        {
            try
            {
                scope._directory = StableDirectoryLease.Acquire(Path.GetDirectoryName(path)!);
                scope._file = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                scope._identity = PhysicalObjectIdentity.Read(scope._file.SafeFileHandle);
                if (PhysicalObjectIdentity.Read(path) != scope._identity) throw new IOException("database_write_identity_changed");
                scope._connection = DatabaseConnections.Open(path, false, true);
            }
            catch
            {
                scope._file?.Dispose(); scope._file = null;
                scope._directory?.Dispose(); scope._directory = null;
                throw;
            }
        }
        if (!scope._file!.CanRead) throw new IOException("database_write_identity_changed");
        return scope._connection;
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (_thread != Environment.CurrentManagedThreadId || !ReferenceEquals(_current, this))
            throw new InvalidOperationException("database_write_scope_order");
        _disposed = true; _current = _previous;
        try { _connection?.Dispose(); }
        finally { try { _file?.Dispose(); } finally { _directory?.Dispose(); } }
    }
}

internal sealed class DatabaseTransactionContext : IDisposable
{
    [ThreadStatic] private static DatabaseTransactionContext? _current;
    private readonly DatabaseTransactionContext? _previous;
    private readonly string _path;
    internal SqliteConnection Connection { get; }
    internal SqliteTransaction Transaction { get; }
    internal bool Durable { get; }
    internal HashSet<string>? DocumentOwners { get; private set; }

    internal static void DocumentWritten(SqliteTransaction transaction, string extensionId)
    {
        if (_current is { } context && ReferenceEquals(context.Transaction, transaction))
            (context.DocumentOwners ??= new(StringComparer.Ordinal)).Add(extensionId);
    }

    internal DatabaseTransactionContext(string path, SqliteConnection connection, SqliteTransaction transaction, bool durable)
    {
        _previous = _current;
        _path = path;
        Connection = connection;
        Transaction = transaction;
        Durable = durable;
        _current = this;
    }

    internal static DatabaseTransactionContext? Find(string path)
    {
        for (var current = _current; current is not null; current = current._previous)
            if (StringComparer.OrdinalIgnoreCase.Equals(path, current._path)) return current;
        return null;
    }

    public void Dispose() => _current = _previous;
}
