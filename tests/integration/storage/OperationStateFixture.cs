using System.Security.Cryptography;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.StorageTests;

internal static class OperationStateFixture
{
    internal static string[] Fingerprints(RuntimeInstance instance, Guid? id = null)
    {
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        using var command = DatabaseConnections.Command(connection, null, """
            SELECT journal_id,revision,document_json FROM operation_state_versions
            WHERE $0 IS NULL OR journal_id=$0 ORDER BY journal_id,revision;
            """, (object?)id?.ToString("D") ?? DBNull.Value);
        using var rows = command.ExecuteReader();
        var fingerprints = new List<string>();
        while (rows.Read())
        {
            var digest = Convert.ToHexStringLower(SHA256.HashData(rows.GetFieldValue<byte[]>(2)));
            fingerprints.Add($"{rows.GetString(0)}/{rows.GetInt64(1)}:{digest}");
        }
        return fingerprints.ToArray();
    }
}
