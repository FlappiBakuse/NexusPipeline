using Microsoft.Data.Sqlite;

namespace NexusPipeline.Platform.Storage.Sqlite;

internal sealed class DatabaseTransactionContext : IDisposable
{
    [ThreadStatic] private static DatabaseTransactionContext? _current;
    private readonly DatabaseTransactionContext? _previous;
    private readonly string _path;
    internal SqliteConnection Connection { get; }
    internal SqliteTransaction Transaction { get; }
    internal bool Durable { get; }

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
