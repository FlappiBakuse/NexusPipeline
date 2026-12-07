using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Security.Cryptography;
using System.Text;

namespace NexusPipeline.Platform.Execution;

internal static class ExecutionRetryOutcomes
{
    internal static string? ReadReason(SqliteConnection connection, SqliteTransaction transaction, ExecutionRetryIntent retry) =>
        ReadReason(connection, transaction, retry, RetryIntentCodec.Identity(retry));

    private static string? ReadReason(SqliteConnection connection, SqliteTransaction transaction, ExecutionRetryIntent retry,
        OperationIdentity source)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT r.outcome_operation_id,r.reason_code,o.subject_id,o.request_digest,o.operation_kind,o.status,o.initial_journal_id FROM main.pending_retries r JOIN main.operations o ON o.operation_id=r.outcome_operation_id WHERE r.operation_id=$id;";
        command.Parameters.AddWithValue("$id", source.OperationId.ToString("D"));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var reason = reader.GetString(1);
        var identity = Identity(retry, source, reason);
        if (reader.GetString(0) != identity.OperationId.ToString("D") || reader.GetString(2) != identity.SubjectId ||
            reader.GetString(3) != identity.RequestDigest || reader.GetString(4) != identity.Kind ||
            reader.GetString(5) != "completed" || !reader.IsDBNull(6)) throw RetryIntentCodec.Invalid();
        return reason;
    }

    internal static bool HasOutcome(SqliteConnection connection, SqliteTransaction transaction, ExecutionRetryIntent retry) =>
        ReadReason(connection, transaction, retry) is not null;

    internal static void RequireWaiting(SqliteConnection connection, SqliteTransaction transaction, ExecutionRetryIntent retry) =>
        RequireWaiting(connection, transaction, retry, RetryIntentCodec.Identity(retry));

    private static void RequireWaiting(SqliteConnection connection, SqliteTransaction transaction, ExecutionRetryIntent retry,
        OperationIdentity source)
    {
        if (ReadReason(connection, transaction, retry, source) is not null) throw new IOException("execution_retry_declined");
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.operations WHERE operation_id=$id);";
        command.Parameters.AddWithValue("$id", retry.Frozen.NextOperationId.ToString("D"));
        if ((long)command.ExecuteScalar()! != 0) throw new IOException("execution_retry_already_accepted");
    }

    internal static void DeclineInside(SqliteConnection connection, SqliteTransaction transaction,
        ExecutionRetryIntent retry, string reason, DateTimeOffset now)
    {
        var source = RetryIntentCodec.Identity(retry);
        if (ExecutionRetryRows.Read(connection, transaction, source.OperationId) != retry) throw RetryIntentCodec.Invalid();
        var identity = Identity(retry, source, reason);
        if (OperationRows.ReadExisting(connection, transaction, identity) is not null)
        {
            if (ReadReason(connection, transaction, retry, source) is null) throw RetryIntentCodec.Invalid();
            return;
        }
        RequireWaiting(connection, transaction, retry, source);
        _ = OperationRows.Accept(connection, transaction, identity, now);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "UPDATE main.pending_retries SET outcome_operation_id=$id,reason_code=$reason WHERE operation_id=$retry AND outcome_operation_id IS NULL;";
        command.Parameters.AddWithValue("$retry", source.OperationId.ToString("D"));
        command.Parameters.AddWithValue("$id", identity.OperationId.ToString("D")); command.Parameters.AddWithValue("$reason", reason);
        command.ExecuteNonQuery();
        command.CommandText = "UPDATE main.operations SET status='completed' WHERE operation_id=$id;";
        if (command.ExecuteNonQuery() != 1 || ReadReason(connection, transaction, retry, source) is null) throw RetryIntentCodec.Invalid();
    }

    private static OperationIdentity Identity(ExecutionRetryIntent retry, OperationIdentity source, string reason)
    {
        if (reason is not ("retry_budget_unknown" or "retry_budget_exhausted" or "retry_sources_unavailable" or
            "retry_authority_revoked" or "retry_run_cancelled")) throw RetryIntentCodec.Invalid();
        var bytes = Encoding.UTF8.GetBytes(source.OperationId.ToString("D") + "/" + source.RequestDigest + "/" + reason);
        return new(RetryIntentCodec.Id(retry.Frozen.RunId, retry.Frozen.NextOrdinal, "decline"), retry.SubjectId,
            // lint-allow: PERF_SHA256_HOT_PATH_GUARD - Preserve the request digest of the durable retry cancellation or decline operation.
            Convert.ToHexStringLower(SHA256.HashData(bytes)), "execution.retry.decline");
    }
}

internal static class ExecutionRetryCancellation
{
    internal const string Kind = "execution.retry.cancel";

    internal static OperationAcceptance Commit(NexusStateDatabase database, Guid operationId, string subject,
        Guid startOperation, Guid runId, Guid attemptId, DateTimeOffset now)
    {
        if (now.Offset != TimeSpan.Zero) throw RetryIntentCodec.Invalid();
        return database.Write((connection, transaction) =>
        {
            var source = StartSourceRows.Read(connection, transaction, startOperation);
            var retry = ExecutionRetryRows.After(connection, transaction, attemptId)
                ?? throw new IOException("execution_retry_not_waiting");
            Require(retry, source, runId, attemptId, subject);
            var identity = Identity(operationId, retry);
            var prior = OperationRows.ReadExisting(connection, transaction, identity);
            if (prior is not null)
            {
                RequireCompleted(connection, transaction, identity, retry);
                return prior;
            }
            ExecutionRetryOutcomes.DeclineInside(connection, transaction, retry, "retry_run_cancelled", now);
            var accepted = OperationRows.Accept(connection, transaction, identity, now);
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "UPDATE main.operations SET initial_journal_id=$journal,status='completed' WHERE operation_id=$id;";
            command.Parameters.AddWithValue("$journal", source.JournalId.ToString("D"));
            command.Parameters.AddWithValue("$id", operationId.ToString("D"));
            if (command.ExecuteNonQuery() != 1) throw RetryIntentCodec.Invalid();
            RequireCompleted(connection, transaction, identity, retry);
            return accepted with { Status = "completed" };
        }, false);
    }

    internal static void VerifyInventory(NexusStateDatabase database)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT o.operation_id,r.operation_id FROM main.operations o LEFT JOIN main.pending_retries r " +
            "ON r.previous_journal_id=o.initial_journal_id WHERE o.operation_kind=$kind ORDER BY o.operation_id;";
        command.Parameters.AddWithValue("$kind", Kind);
        var pairs = new List<(Guid Operation, Guid Retry)>();
        using (var rows = command.ExecuteReader()) while (rows.Read())
        {
            if (rows.IsDBNull(1)) throw RetryIntentCodec.Invalid();
            pairs.Add((Guid.ParseExact(rows.GetString(0), "D"), Guid.ParseExact(rows.GetString(1), "D")));
        }
        foreach (var pair in pairs)
        {
            var retry = ExecutionRetryRows.Read(connection, transaction, pair.Retry);
            var source = StartSourceRows.Read(connection, transaction, retry.PreviousOperationId);
            Require(retry, source, retry.Frozen.RunId, retry.Frozen.PreviousAttemptId, retry.SubjectId);
            RequireCompleted(connection, transaction, Identity(pair.Operation, retry), retry);
        }
    }

    private static void Require(ExecutionRetryIntent retry, FrozenStartSource source,
        Guid runId, Guid attemptId, string subject)
    {
        if (retry.SubjectId != subject || source.Identity.SubjectId != subject || source.RunId != runId ||
            source.JournalId != retry.PreviousJournalId || source.Identity.OperationId != retry.PreviousOperationId ||
            retry.Frozen.RunId != runId || retry.Frozen.PreviousAttemptId != attemptId ||
            retry.Frozen.NextOrdinal != source.AttemptOrdinal + 1) throw new OperationConflictException();
    }

    private static OperationIdentity Identity(Guid operationId, ExecutionRetryIntent retry)
    {
        var source = RetryIntentCodec.Identity(retry);
        var bytes = Encoding.UTF8.GetBytes(source.OperationId.ToString("D") + "/" + source.RequestDigest + "/retry_run_cancelled");
        // lint-allow: PERF_SHA256_HOT_PATH_GUARD - Preserve the request digest of the durable retry cancellation or decline operation.
        return new(operationId, retry.SubjectId, Convert.ToHexStringLower(SHA256.HashData(bytes)), Kind);
    }

    private static void RequireCompleted(SqliteConnection connection, SqliteTransaction transaction,
        OperationIdentity identity, ExecutionRetryIntent retry)
    {
        if (OperationRows.ReadExisting(connection, transaction, identity)?.Status != "completed" ||
            ExecutionRetryOutcomes.ReadReason(connection, transaction, retry) != "retry_run_cancelled")
            throw RetryIntentCodec.Invalid();
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT initial_journal_id FROM main.operations WHERE operation_id=$id;";
        command.Parameters.AddWithValue("$id", identity.OperationId.ToString("D"));
        if (command.ExecuteScalar() as string != retry.PreviousJournalId.ToString("D"))
            throw RetryIntentCodec.Invalid();
    }
}
