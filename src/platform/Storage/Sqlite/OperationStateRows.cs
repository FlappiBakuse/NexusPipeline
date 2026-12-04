using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Journals;

namespace NexusPipeline.Platform.Storage.Sqlite;

internal static class OperationStateRows
{
    internal static bool Exists(SqliteConnection connection, SqliteTransaction transaction, Guid id)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT 1 FROM operation_state_versions WHERE journal_id=$0 LIMIT 1;", id.ToString("D"));
        return command.ExecuteScalar() is not null;
    }

    internal static JournalDocument? Read(SqliteConnection connection, SqliteTransaction transaction,
        Guid instanceId, Guid id, long? revision = null)
    {
        using var command = revision is { } exact
            ? DatabaseConnections.Command(connection, transaction,
                "SELECT revision, document_json FROM operation_state_versions WHERE journal_id=$0 AND revision=$1;",
                id.ToString("D"), exact)
            : DatabaseConnections.Command(connection, transaction,
                "SELECT revision, document_json FROM operation_state_versions WHERE journal_id=$0 ORDER BY revision DESC LIMIT 1;",
                id.ToString("D"));
        using var row = command.ExecuteReader();
        return row.Read() ? Read(row, instanceId, id) : null;
    }

    internal static IReadOnlyList<JournalDocument> ReadTransitions(SqliteConnection connection, SqliteTransaction transaction,
        Guid instanceId, Guid id, long after = 0)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT revision, document_json FROM operation_state_versions WHERE journal_id=$0 AND revision>$1 ORDER BY revision;",
            id.ToString("D"), after);
        using var rows = command.ExecuteReader();
        var documents = new List<JournalDocument>();
        while (rows.Read())
        {
            var document = Read(rows, instanceId, id);
            if (document.Revision != after + documents.Count + 1) throw new IOException("journal_revision_conflict");
            documents.Add(document);
        }
        if (after == 0 && documents.Count == 0) throw new IOException("journal_history_limit_or_missing");
        return documents.AsReadOnly();
    }

    internal static void Insert(SqliteConnection connection, SqliteTransaction transaction, JournalDocument document)
    {
        var inserted = DatabaseConnections.Execute(connection, transaction,
            "INSERT INTO operation_state_versions(journal_id,revision,document_json) VALUES($0,$1,$2) ON CONFLICT DO NOTHING;",
            document.JournalId, document.Revision, document.Export());
        if (inserted != 1) throw new IOException("journal_revision_conflict");
    }

    private static JournalDocument Read(SqliteDataReader row, Guid instanceId, Guid id)
    {
        var document = JournalDocument.ReadPersisted(row.GetFieldValue<byte[]>(1));
        if (document.InstanceId != instanceId || document.JournalId != id || document.Revision != row.GetInt64(0))
            throw new IOException("journal_state_unbound");
        return document;
    }
}
