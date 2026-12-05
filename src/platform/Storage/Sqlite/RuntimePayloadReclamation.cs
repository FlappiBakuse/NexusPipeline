using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace NexusPipeline.Platform.Storage.Sqlite;

internal static partial class RuntimePayloadReclamation
{
    // The instance writer lease is held and startup recovery has settled. No HTTP, scheduling,
    // plugin, or execution producer has started publishing payloads for this owner yet.
    internal static int AfterRecovery(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease)
    {
        lease.VerifyHeld(instance);
        if (database.HistoryRebuildPending || database.Recovery.RequiresConfirmation) return 0;
        var removed = database.Write(Sweep, false);
        if (removed != 0)
        {
            using var connection = DatabaseConnections.Open(database.DatabasePath, false, true);
            using var checkpoint = DatabaseConnections.Command(connection, null, "PRAGMA wal_checkpoint(PASSIVE);");
            checkpoint.ExecuteNonQuery();
        }
        return removed;
    }

    private static int Sweep(SqliteConnection connection, SqliteTransaction transaction)
    {
        var remaining = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        using (var index = DatabaseConnections.Command(connection, transaction, "SELECT digest,reference FROM runtime_payloads;"))
        using (var rows = index.ExecuteReader())
            while (rows.Read())
            {
                var digest = rows.GetString(0);
                var reference = rows.GetString(1);
                if (reference != BlobReference.Plan(digest, 0).RelativePath && reference != BlobReference.Content(digest, 0).RelativePath)
                    throw new IOException("runtime_payload_reference_invalid");
                if (!remaining.TryGetValue(digest, out var references)) remaining.Add(digest, references = []);
                references.Add(reference);
            }
        if (remaining.Count == 0) return 0;

        var reachable = new Queue<string>();
        foreach (var (table, columns) in ReferenceColumns(connection, transaction))
        {
            using var query = DatabaseConnections.Command(connection, transaction, $"SELECT {string.Join(',', columns)} FROM main.{table};");
            using var rows = query.ExecuteReader();
            while (remaining.Count > 0 && rows.Read())
                for (var index = 0; index < rows.FieldCount; index++) Mark(rows.GetValue(index));
            if (remaining.Count == 0) return 0;
        }

        using var payload = DatabaseConnections.Command(connection, transaction, "SELECT bytes FROM runtime_payloads WHERE reference=$0;", "");
        while (remaining.Count != 0 && reachable.TryDequeue(out var reference))
        {
            payload.Parameters[0].Value = reference;
            Mark(payload.ExecuteScalar());
        }

        using var delete = DatabaseConnections.Command(connection, transaction, "DELETE FROM runtime_payloads WHERE reference=$0;", "");
        var removed = 0;
        foreach (var reference in remaining.Values.SelectMany(references => references))
        {
            delete.Parameters[0].Value = reference;
            removed += delete.ExecuteNonQuery();
        }
        return removed;

        void Mark(object? value)
        {
            if ((value switch { string text => text, byte[] bytes => Encoding.UTF8.GetString(bytes), _ => null }) is not { } textValue)
                return;
            foreach (var match in Digest().EnumerateMatches(textValue))
                if (remaining.Remove(textValue.Substring(match.Index, match.Length), out var references))
                    foreach (var reference in references) reachable.Enqueue(reference);
        }
    }

    // STRICT tables store reference paths and bare digests in TEXT or UTF-8 BLOB documents.
    // The database catalog includes business rows added alongside new producers and excludes the payload graph itself.
    private static IEnumerable<(string Table, string[] Columns)> ReferenceColumns(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT source.name, field.name FROM main.sqlite_schema AS source
            JOIN pragma_table_xinfo(source.name, 'main') AS field
            WHERE source.type='table' AND source.name NOT GLOB 'sqlite_*' AND source.name<>'runtime_payloads'
              AND field.hidden=0 AND field.type IN ('TEXT','BLOB')
            ORDER BY source.name,field.cid;
            """);
        var fields = new List<(string Table, string Column)>();
        using (var rows = command.ExecuteReader())
            while (rows.Read()) fields.Add((rows.GetString(0), rows.GetString(1)));
        return fields.GroupBy(value => value.Table).Select(group => (Quote(group.Key), group.Select(value => Quote(value.Column)).ToArray()));

        static string Quote(string value) => '"' + value.Replace("\"", "\"\"", StringComparison.Ordinal) + '"';
    }

    [GeneratedRegex("(?<![0-9a-f])[0-9a-f]{64}(?![0-9a-f])", RegexOptions.CultureInvariant)]
    private static partial Regex Digest();
}
