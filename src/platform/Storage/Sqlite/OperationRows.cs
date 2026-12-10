using System.Globalization;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Execution;

namespace NexusPipeline.Platform.Storage.Sqlite;

internal static class OperationRows
{
    internal static OperationSnapshot? ReadOwned(SqliteConnection connection, SqliteTransaction transaction,
        Guid operationId, string subject)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT subject_id,operation_kind,status,initial_journal_id FROM main.operations WHERE operation_id=$id;";
        command.Parameters.AddWithValue("$id", operationId.ToString("D"));
        using var row = command.ExecuteReader();
        if (!row.Read() || row.GetString(0) != subject) return null;
        var kind = row.GetString(1); var status = row.GetString(2);
        Guid? journalId = null;
        if (!row.IsDBNull(3))
        {
            if (!Guid.TryParseExact(row.GetString(3), "D", out var parsed) || parsed == Guid.Empty)
                throw new IOException("operation_query_registration_invalid");
            journalId = parsed;
        }
        if (kind.Length is < 1 or > 120 || status is not ("accepted" or "completed"))
            throw new IOException("operation_query_registration_invalid");
        return new(operationId, kind, status, journalId);
    }

    internal static OperationAcceptance Accept(SqliteConnection connection, SqliteTransaction transaction, OperationIdentity identity, DateTimeOffset acceptedAt)
    {
        var found = ReadExisting(connection, transaction, identity);
        if (found is not null) return found;
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO main.operations(operation_id,subject_id,request_digest,operation_kind,status,created_at) VALUES($id,$subject,$digest,$kind,'accepted',$created);";
        command.Parameters.AddWithValue("$id", identity.OperationId.ToString("D"));
        command.Parameters.AddWithValue("$subject", identity.SubjectId);
        command.Parameters.AddWithValue("$digest", identity.RequestDigest);
        command.Parameters.AddWithValue("$kind", identity.Kind);
        command.Parameters.AddWithValue("$created", acceptedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
        StorageRuntimeServices.Current.OperationAccepted(connection, transaction, identity);
        return new(identity.OperationId, true, "accepted");
    }

    internal static OperationAcceptance? ReadExisting(SqliteConnection connection, SqliteTransaction? transaction, OperationIdentity identity)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT subject_id, request_digest, operation_kind, status FROM main.operations WHERE operation_id=$id;";
        command.Parameters.AddWithValue("$id", identity.OperationId.ToString("D"));
        using (var existing = command.ExecuteReader())
        {
            if (existing.Read())
            {
                if (existing.GetString(0) != identity.SubjectId || existing.GetString(1) != identity.RequestDigest || existing.GetString(2) != identity.Kind)
                    throw new OperationConflictException();
                return new(identity.OperationId, false, existing.GetString(3));
            }
        }
        return null;
    }
}

public sealed class OperationQueryService : IOperationQueries
{
    private readonly RuntimeInstance _instance;
    private readonly InstanceLease _lease;
    private readonly NexusStateDatabase _database;

    public OperationQueryService(RuntimeInstance instance, InstanceLease lease, NexusStateDatabase database)
    {
        lease.VerifyHeld(instance);
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot)
            throw new IOException("operation_query_instance_unbound");
        _instance = instance; _lease = lease; _database = database;
    }

    public OperationSnapshot? Read(Guid operationId, string subject)
    {
        _lease.VerifyHeld(_instance);
        if (operationId == Guid.Empty || subject is not { Length: >= 1 and <= 256 } || subject.Any(char.IsControl))
            throw new ArgumentException("operation_query_identity_invalid");
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var result = OperationRows.ReadOwned(connection, transaction, operationId, subject);
        if (_lease.IsSimulation && result?.Kind is "execution.start" or "execution.cancel" or ExecutionRetryCancellation.Kind &&
            DebugExecutionOperations.Read(connection, transaction, operationId) is { } execution)
            result = result with
            {
                RunId = execution.RunId, AttemptId = execution.AttemptId, ReasonCode = execution.ReasonCode,
                Status = execution.ReasonCode is null ? result.Status : "failed"
            };
        transaction.Commit(); return result;
    }
}
