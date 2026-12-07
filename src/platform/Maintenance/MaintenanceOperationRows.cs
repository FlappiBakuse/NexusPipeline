using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Maintenance;

internal sealed record MaintenanceOperationRow(OperationIdentity Identity, BlobReference Plan, BlobReference Source,
    HostUpdateState State, Guid? HandoffId, string? TerminalCode, Guid? InitialJournalId);

internal static class MaintenanceOperationRows
{
    private sealed record Payload(BlobReference Plan, BlobReference Source, Guid? HandoffId, string? TerminalCode);
    private const string Select = """
        SELECT operation_id,subject_id,request_digest,status,initial_journal_id,maintenance_json
        FROM operations WHERE operation_kind='maintenance.update'
        """;

    internal static MaintenanceOperationRow? ReadOwned(SqliteConnection connection, SqliteTransaction transaction, Guid operationId, string subject)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            Select + " AND operation_id=$0 AND subject_id=$1;", operationId.ToString("D"), subject);
        using var row = command.ExecuteReader();
        return row.Read() ? Decode(row) : null;
    }

    internal static void InsertPending(SqliteConnection connection, SqliteTransaction transaction, OperationIdentity identity,
        BlobReference plan, BlobReference source)
    {
        if (!StoredPlanFormat.IsReference(plan) || !StoredPlanFormat.IsReference(source)) throw Invalid();
        var payload = JsonSerializer.Serialize(new Payload(plan, source, null, null), RuntimeDocumentFile.Json);
        if (DatabaseConnections.Execute(connection, transaction, """
            UPDATE operations SET maintenance_json=$0 WHERE operation_id=$1 AND maintenance_json IS NULL
              AND operation_kind='maintenance.update' AND status='accepted' AND initial_journal_id IS NULL;
            """, payload, identity.OperationId) != 1) throw Invalid();
    }

    internal static void CancelPending(SqliteConnection connection, SqliteTransaction transaction, MaintenanceOperationRow expected)
    {
        if (expected.State != HostUpdateState.Pending || DatabaseConnections.Execute(connection, transaction, """
            UPDATE operations SET status='completed',
                maintenance_json=json_set(maintenance_json,'$.terminalCode','cancelled-before-handoff')
            WHERE operation_id=$0 AND operation_kind='maintenance.update' AND status='accepted' AND initial_journal_id IS NULL
              AND json_extract(maintenance_json,'$.handoffId') IS NULL
              AND NOT EXISTS(SELECT 1 FROM operation_journals WHERE operation_id=$0);
            """, expected.Identity.OperationId) != 1) throw Invalid();
    }

    internal static void MarkStarting(SqliteConnection connection, SqliteTransaction transaction, MaintenanceOperationRow expected, Guid handoffId)
    {
        if (expected.State != HostUpdateState.Pending || handoffId == Guid.Empty ||
            DatabaseConnections.Execute(connection, transaction, """
            UPDATE operations SET maintenance_json=json_set(maintenance_json,'$.handoffId',$0)
            WHERE operation_id=$1 AND operation_kind='maintenance.update' AND status='accepted' AND initial_journal_id IS NULL
              AND json_extract(maintenance_json,'$.handoffId') IS NULL
              AND NOT EXISTS(SELECT 1 FROM operation_journals WHERE operation_id=$1);
            """, handoffId, expected.Identity.OperationId) != 1) throw Invalid();
    }

    internal static void Finish(SqliteConnection connection, SqliteTransaction transaction, Guid operation, Guid journal,
        Guid handoff, string terminal, bool completed)
    {
        if (DatabaseConnections.Execute(connection, transaction, """
            UPDATE operations SET status=$0,maintenance_json=json_set(maintenance_json,'$.terminalCode',$1)
            WHERE operation_id=$2 AND initial_journal_id=$3 AND operation_kind='maintenance.update' AND status='accepted'
              AND json_extract(maintenance_json,'$.handoffId')=$4 AND json_extract(maintenance_json,'$.terminalCode') IS NULL;
            """, completed ? "completed" : "accepted", terminal, operation, journal, handoff) != 1) throw Invalid();
    }

    internal static IEnumerable<MaintenanceOperationRow> ReadAll(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = DatabaseConnections.Command(connection, transaction, Select + " ORDER BY operation_id;");
        using var rows = command.ExecuteReader();
        while (rows.Read()) yield return Decode(rows);
    }

    private static MaintenanceOperationRow Decode(SqliteDataReader row)
    {
        var identity = new OperationIdentity(Guid.Parse(row.GetString(0)), row.GetString(1), row.GetString(2), "maintenance.update");
        var complete = row.GetString(3) == "completed";
        Guid? journal = row.IsDBNull(4) ? null : Guid.Parse(row.GetString(4));
        var payload = row.IsDBNull(5) ? throw Invalid() :
            JsonSerializer.Deserialize<Payload>(row.GetString(5), RuntimeDocumentFile.Json) ?? throw Invalid();
        if ((journal is null) != (payload.HandoffId is null) || journal == Guid.Empty || payload.HandoffId == Guid.Empty ||
            complete && payload.TerminalCode is null ||
            journal is null && payload.TerminalCode != (complete ? "cancelled-before-handoff" : null) ||
            !StoredPlanFormat.IsReference(payload.Plan) || !StoredPlanFormat.IsReference(payload.Source))
            throw Invalid();
        var state = (journal is null, complete, payload.TerminalCode is null) switch
        {
            (true, true, _) => HostUpdateState.Cancelled,
            (true, false, _) => HostUpdateState.Pending,
            (false, true, _) => HostUpdateState.Completed,
            (false, false, true) => HostUpdateState.Starting,
            _ => HostUpdateState.Quarantined
        };
        return new(identity, payload.Plan, payload.Source, state, payload.HandoffId, payload.TerminalCode, journal);
    }

    private static IOException Invalid() => new("maintenance_operation_unbound");
}
