using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed record AttemptTiming(DateTimeOffset StartedAt, DateTimeOffset EndedAt, long ElapsedMilliseconds, bool Automatic)
{
    internal static AttemptTiming? Read(SqliteConnection connection, SqliteTransaction transaction, Guid operationId)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT execution_started_ticks,execution_ended_ticks,execution_elapsed_ms,execution_automatic
            FROM main.operations WHERE operation_id=$0;
            """, operationId.ToString("D"));
        using var row = command.ExecuteReader();
        return row.Read() && !row.IsDBNull(0)
            ? new(new(row.GetInt64(0), TimeSpan.Zero), new(row.GetInt64(1), TimeSpan.Zero), row.GetInt64(2), row.GetBoolean(3))
            : null;
    }

    internal void Write(SqliteConnection connection, SqliteTransaction transaction, Guid operationId) =>
        DatabaseConnections.Execute(connection, transaction, """
            UPDATE main.operations SET execution_started_ticks=$0, execution_ended_ticks=$1, execution_elapsed_ms=$2,
                execution_automatic=$3 WHERE operation_id=$4;
            """, StartedAt.UtcTicks, EndedAt.UtcTicks, ElapsedMilliseconds, Automatic ? 1 : 0, operationId.ToString("D"));
}

public sealed class AttemptReceiptStore(NexusStateDatabase database) : IAttemptReceiptReader
{
    internal const string ReceiptColumns = "run_id,ordinal,journal_id,operation_id,plan_digest,source_receipt_digest," +
        "engine_outcome,business_outcome,lifecycle_outcome,recovery_outcome,reason_code";

    internal readonly record struct StoredReceipt(string RunId, int Ordinal, string JournalId, string OperationId,
        string PlanDigest, string SourceReceiptDigest, EngineOutcome Engine, BusinessOutcome Business,
        LifecycleOutcome Lifecycle, RecoveryOutcome Recovery, string ReasonCode)
    {
        internal AttemptReceipt Bind(Guid attemptId)
        {
            var facts = new AttemptFacts(Guid.Parse(RunId), attemptId, Ordinal, Engine, Business, Lifecycle, Recovery, ReasonCode);
            return new(Guid.Parse(JournalId), Guid.Parse(OperationId), PlanDigest, SourceReceiptDigest, facts);
        }
    }

    internal static void ProjectInside(SqliteConnection connection, SqliteTransaction transaction, RunAttemptPlan plan,
        JournalDocument document, AttemptFacts facts)
    {
        if (document.Kind != JournalKind.RunAttempt || document.Phase != JournalPhase.Committed || document.JournalId != Guid.Parse(plan.JournalId) ||
            document.Root.GetProperty("operationId").GetString() != plan.OperationId || facts.RunId != Guid.Parse(plan.RunId) ||
            facts.AttemptId != Guid.Parse(plan.AttemptId) || facts.Ordinal != plan.AttemptOrdinal) throw new IOException("attempt_receipt_unbound");
        var receipt = AttemptResultCodec.Receipt(plan, document, facts);
        var prior = ReadInside(connection, transaction, receipt.Facts.AttemptId);
        if (prior is not null)
        {
            if (prior != receipt) throw new IOException("attempt_receipt_replay_conflict");
            CompleteOperation(connection, transaction, receipt, pendingHistory: false);
            return;
        }
        InsertInside(connection, transaction, receipt);
        CompleteOperation(connection, transaction, receipt, pendingHistory: true);
    }

    internal static void InsertInside(SqliteConnection connection, SqliteTransaction transaction, AttemptReceipt receipt)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO main.attempt_receipts VALUES($attempt,$run,$ordinal,$journal,$operation,$plan,$source,$engine,$business,$lifecycle,$recovery,$reason);";
        command.Parameters.AddWithValue("$attempt", receipt.Facts.AttemptId.ToString("D"));
        command.Parameters.AddWithValue("$run", receipt.Facts.RunId.ToString("D"));
        command.Parameters.AddWithValue("$ordinal", receipt.Facts.Ordinal);
        command.Parameters.AddWithValue("$journal", receipt.JournalId.ToString("D"));
        command.Parameters.AddWithValue("$operation", receipt.OperationId.ToString("D"));
        command.Parameters.AddWithValue("$plan", receipt.PlanDigest);
        command.Parameters.AddWithValue("$source", receipt.SourceReceiptDigest);
        command.Parameters.AddWithValue("$engine", (int)receipt.Facts.Engine);
        command.Parameters.AddWithValue("$business", (int)receipt.Facts.Business);
        command.Parameters.AddWithValue("$lifecycle", (int)receipt.Facts.Lifecycle);
        command.Parameters.AddWithValue("$recovery", (int)receipt.Facts.Recovery);
        command.Parameters.AddWithValue("$reason", receipt.Facts.ReasonCode);
        command.ExecuteNonQuery();
    }

    internal static void CompleteOperation(SqliteConnection connection, SqliteTransaction transaction, AttemptReceipt receipt, bool pendingHistory)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = """
            UPDATE main.operations SET status='completed', execution_history_pending=MAX(execution_history_pending,$pending)
            WHERE operation_id=$operation AND initial_journal_id=$journal AND status IN ('accepted','completed');
            """;
        command.Parameters.AddWithValue("$pending", pendingHistory ? 1 : 0);
        command.Parameters.AddWithValue("$operation", receipt.OperationId.ToString("D"));
        command.Parameters.AddWithValue("$journal", receipt.JournalId.ToString("D"));
        if (command.ExecuteNonQuery() != 1) throw new IOException("attempt_receipt_operation_unbound");
    }

    public AttemptReceipt? Read(Guid attemptId)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        return ReadInside(connection, null, attemptId);
    }

    internal static AttemptReceipt? ReadInside(SqliteConnection connection, SqliteTransaction? transaction, Guid attemptId)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT " + ReceiptColumns + " FROM main.attempt_receipts WHERE attempt_id=$id;";
        command.Parameters.AddWithValue("$id", attemptId.ToString("D"));
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        return ReadColumns(reader, 0, reader.GetInt32(1)).Bind(attemptId);
    }

    internal static StoredReceipt ReadColumns(SqliteDataReader reader, int offset, int ordinal) => new(
        reader.GetString(offset), ordinal, reader.GetString(offset + 2), reader.GetString(offset + 3),
        reader.GetString(offset + 4), reader.GetString(offset + 5), (EngineOutcome)reader.GetInt32(offset + 6),
        (BusinessOutcome)reader.GetInt32(offset + 7), (LifecycleOutcome)reader.GetInt32(offset + 8),
        (RecoveryOutcome)reader.GetInt32(offset + 9), reader.GetString(offset + 10));
}

internal static class CommittedAttemptJournal
{
    internal static JournalDocument Read(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        RegisteredJournal registered, RunAttemptPlan attempt)
    {
        if (registered is not { Kind: JournalKind.RunAttempt, Phase: JournalPhase.Committed } ||
            registered.Revision is < 1 or > JournalCapacityLimits.MaximumRevisions) throw Invalid();
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var current = OperationRecoveryStore.ReadInside(connection, transaction, registered.JournalId);
        AttemptPreparedBinding.RequireRegistration(current, attempt);
        var receipt = AttemptReceiptStore.ReadInside(connection, transaction, Guid.Parse(attempt.AttemptId)) ?? throw Invalid();
        using var operation = DatabaseConnections.Command(connection, transaction,
            "SELECT EXISTS(SELECT 1 FROM main.operations WHERE operation_id=$0 AND initial_journal_id=$1 AND status='completed');",
            current.OperationId.ToString("D"), current.JournalId.ToString("D"));
        if (current.Phase != registered.Phase || current.Revision != registered.Revision ||
            current.PlanPath != registered.PlanPath || current.PlanDigest != registered.PlanDigest ||
            receipt.JournalId != current.JournalId || receipt.OperationId != current.OperationId ||
            receipt.PlanDigest != current.PlanDigest || (long)operation.ExecuteScalar()! != 1) throw Invalid();
        var document = OperationStateRows.Read(connection, transaction, instance.InstanceId, current.JournalId, default) ?? throw Invalid();
        if (document.InstanceId != instance.InstanceId || document.JournalId != current.JournalId ||
            document.Kind != current.Kind || document.Phase != current.Phase || document.Revision != current.Revision ||
            document.PlanPath != current.PlanPath || document.PlanDigest != current.PlanDigest ||
            !document.Root.GetProperty("resourceKeys").EnumerateArray().Select(item => item.GetString()).SequenceEqual(current.ResourceKeys) ||
            AttemptPreparedBinding.ExpectedReceipt(attempt, document) != receipt) throw Invalid();
        // The receipt atomically anchors the complete append-only terminal document; prefix replay belongs to temporal consumers.
        transaction.Commit();
        return document;
    }

    private static IOException Invalid() => new("execution_committed_reference_unbound");
}
