using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Processes;

namespace NexusPipeline.Platform.Storage.Sqlite;

internal static class JournalResourceClaims
{
    internal static void Insert(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, IReadOnlyList<ResourceClaim> claims)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO main.journal_resource_claims VALUES($journal,$resource,$mode);";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        var key = command.Parameters.Add("$resource", SqliteType.Text); var mode = command.Parameters.Add("$mode", SqliteType.Integer);
        foreach (var claim in claims)
        {
            if (!Enum.IsDefined(claim.Mode)) throw new IOException("journal_resource_claim_mode_invalid");
            key.Value = claim.ResourceKey; mode.Value = (int)claim.Mode; command.ExecuteNonQuery();
        }
    }

    internal static IReadOnlyDictionary<string, ResourceClaimMode> Read(NexusStateDatabase database, Guid journalId)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        return ReadInside(connection, transaction, journalId);
    }

    internal static IReadOnlyDictionary<string, ResourceClaimMode> ReadInside(SqliteConnection connection,
        SqliteTransaction transaction, Guid journalId) => ReadBatch(connection, transaction, [journalId])[journalId];

    internal static Dictionary<Guid, Dictionary<string, ResourceClaimMode>> ReadBatch(SqliteConnection connection,
        SqliteTransaction transaction, IReadOnlyList<Guid> journals)
    {
        if (journals.Count is < 1 or > 128 || journals.Distinct().Count() != journals.Count)
            throw new IOException("journal_resource_claim_batch_invalid");
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        var parameters = journals.Select((id, index) =>
        {
            var name = "$journal" + index;
            command.Parameters.AddWithValue(name, id.ToString("D"));
            return name;
        });
        command.CommandText = "SELECT journal_id,resource_key,mode FROM main.journal_resource_claims WHERE journal_id IN (" +
            string.Join(',', parameters) + ") ORDER BY journal_id,resource_key;";
        var result = journals.ToDictionary(id => id, _ => new Dictionary<string, ResourceClaimMode>(StringComparer.Ordinal));
        using var timing = StartupProfile.Measure("journal.claims-query");
        using var row = command.ExecuteReader();
        while (row.Read())
        {
            var claims = result[Guid.ParseExact(row.GetString(0), "D")];
            var mode = (ResourceClaimMode)row.GetInt32(2);
            if (!Enum.IsDefined(mode) || claims.Count >= 4096) throw new IOException("journal_resource_claims_invalid");
            claims.Add(row.GetString(1), mode);
        }
        return result;
    }
}

internal static class JournalWriterPolicy
{
    internal static void Require(JournalWriter writer)
    {
        if (writer is null || writer.Process is not { } process || writer.WriterId == Guid.Empty || process.ProcessId < 1 ||
            process.CreatedAtUtc.Kind != DateTimeKind.Utc || process.CreatedAtUtc.ToFileTimeUtc() < 1 ||
            string.IsNullOrEmpty(process.UserSid) || !process.UserSid.StartsWith("S-1-", StringComparison.Ordinal) ||
            process.UserSid.Length > 184 || process.UserSid.Contains('\0') || string.IsNullOrEmpty(process.ImagePath) ||
            process.ImagePath.Length > 32767 || PhysicalPathPolicy.NormalizeSyntax(process.ImagePath) != process.ImagePath ||
            !FileEffectRows.IsDigest(process.ImageSha256)) throw new IOException("journal_writer_identity_invalid");
    }
}

public sealed record JournalWriter(Guid WriterId, ProcessIdentity Process);
public sealed record WriterStopObservation(bool IsComplete, WriterState State);

internal static class JournalWriterRegistration
{
    private static readonly Lazy<JournalWriter> Current = new(() => OperatingSystem.IsWindows()
        ? new(Guid.NewGuid(), ProcessIdentityReader.Read(Environment.ProcessId)) : throw new PlatformNotSupportedException());
    internal static JournalWriter CurrentWriter => Current.Value;

    internal static void Insert(SqliteConnection connection, SqliteTransaction transaction, Guid journalId, JournalWriter writer)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO main.journal_writers VALUES($journal,$writer,$pid,$created,$path,$hash,$sid,$elevated);";
        command.Parameters.AddWithValue("$journal", journalId.ToString("D"));
        command.Parameters.AddWithValue("$writer", writer.WriterId.ToString("D"));
        command.Parameters.AddWithValue("$pid", writer.Process.ProcessId);
        command.Parameters.AddWithValue("$created", writer.Process.CreatedAtUtc.ToFileTimeUtc());
        command.Parameters.AddWithValue("$path", writer.Process.ImagePath);
        command.Parameters.AddWithValue("$hash", writer.Process.ImageSha256);
        command.Parameters.AddWithValue("$sid", writer.Process.UserSid);
        command.Parameters.AddWithValue("$elevated", writer.Process.IsElevated ? 1 : 0);
        command.ExecuteNonQuery();
    }
}
