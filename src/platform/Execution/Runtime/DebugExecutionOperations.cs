using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Execution;

internal sealed class DebugExecutionOperations(RuntimeInstance instance, NexusStateDatabase database)
{
    private const string Format = "nexus.debug.execution-source";
    private const string Source = """
        FROM operations o JOIN operation_journals j ON j.journal_id=o.initial_journal_id
        JOIN runtime_payloads p ON p.reference=j.plan_path AND p.digest=j.plan_digest
        WHERE json_extract(CAST(p.bytes AS TEXT),'$.format')='nexus.debug.execution-source'
        """;

    internal sealed record Attempt(Guid OperationId, Guid RunId, Guid AttemptId, Guid JournalId, int Ordinal);

    internal (ExecutionControlAcceptance Result, Guid JournalId)? Replay(OperationIdentity identity)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var acceptance = OperationRows.ReadExisting(connection, transaction, identity);
        if (acceptance is null) return null;
        var snapshot = Read(connection, transaction, identity.OperationId) ?? throw new OperationConflictException();
        if (snapshot.ReasonCode is not null) acceptance = acceptance with { Status = "failed" };
        return (Describe(acceptance, snapshot.RunId, snapshot.AttemptId, identity.Kind), snapshot.JournalId);
    }

    internal string? ReadCancellationKind(Guid id, string subject)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        return OperationRows.ReadOwned(connection, transaction, id, subject)?.Kind;
    }

    internal (OperationAcceptance Acceptance, string PlanDigest) Start(OperationIdentity identity, ExecutionSelectionRequest request, Attempt attempt,
        DateTimeOffset now, Guid? previousOperation, bool automatic, PreparedExecutionOrigin? origin = null) => database.Write((connection, transaction) =>
    {
        origin?.RequireSimulationInside(connection, transaction);
        if (previousOperation is null)
        {
            if (database.AutomationConfig.ReadRevision(connection, transaction) != request.ExpectedCatalogRevision)
                throw new ExecutionSelectionException("execution_catalog_revision_conflict");
            if (HostSettingsRows.ReadCurrent(connection, transaction).Revision != request.ExpectedSettingsRevision)
                throw new ExecutionSelectionException("execution_settings_revision_conflict");
        }
        var accepted = OperationRows.Accept(connection, transaction, identity, now);
        if (!accepted.IsNew) throw new OperationConflictException();
        var source = new RuntimePayloadRows(instance).Save(RuntimeDocumentFile.Encode(new
        {
            format = Format, attempt.RunId, attempt.AttemptId
        }), json: true);
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO operation_journals(journal_id,operation_id,operation_kind,phase,revision,plan_path,plan_digest,created_at)
            VALUES($0,$1,'runAttempt','committed',1,$2,$3,$4);
            UPDATE operations SET initial_journal_id=$0,execution_run_id=$5,execution_attempt_ordinal=$6,
                execution_request_json=$7,execution_previous_operation_id=$8,execution_started_ticks=$9,execution_automatic=$10
            WHERE operation_id=$1;
            """, Id(attempt.JournalId), Id(attempt.OperationId), source.RelativePath, source.Sha256,
            now.ToString("O", CultureInfo.InvariantCulture), Id(attempt.RunId), attempt.Ordinal,
            Encoding.UTF8.GetString(ExecutionStartIdentity.Encode(request)),
            previousOperation is { } previous ? Id(previous) : DBNull.Value, now.UtcTicks, automatic ? 1 : 0);
        return (accepted, source.Sha256);
    }, durable: false);

    internal ExecutionControlAcceptance Cancel(OperationIdentity identity, Attempt attempt, DateTimeOffset now) =>
        database.Write((connection, transaction) =>
        {
            var accepted = OperationRows.Accept(connection, transaction, identity, now);
            DatabaseConnections.Execute(connection, transaction,
                "UPDATE operations SET status='completed',initial_journal_id=$0 WHERE operation_id=$1;",
                Id(attempt.JournalId), Id(identity.OperationId));
            return Describe(accepted with { Status = "completed" }, attempt.RunId, attempt.AttemptId, identity.Kind);
        }, durable: false);

    internal void Complete(RunSummary summary, string path, IReadOnlyList<NotificationRoute> routes)
    {
        database.Write((connection, transaction) =>
        {
            var final = summary.Attempts[^1].Receipt!;
            if (AttemptReceiptStore.ReadInside(connection, transaction, final.Facts.AttemptId) == final) return true;
            var display = summary.Display!;
            for (var index = 0; index < summary.Attempts.Count; index++)
            {
                var receipt = summary.Attempts[index].Receipt!;
                var timing = display.Attempts[index];
                AttemptReceiptStore.InsertInside(connection, transaction, receipt);
                new AttemptTiming(timing.StartedAt!.Value, timing.EndedAt!.Value, timing.DurationMilliseconds!.Value,
                    display.Mode == "auto").Write(connection, transaction, receipt.OperationId);
                AttemptReceiptStore.CompleteOperation(connection, transaction, receipt, pendingHistory: false);
            }
            RunSummaryArchive.Index(connection, transaction, summary, path);
            NotificationRuntime.RecordSimulatedRun(database, connection, transaction, final, routes, summary.Record.EndedAt);
            return true;
        }, durable: false);
    }

    internal void FailArchive(IReadOnlyList<Guid> operations)
    {
        database.Write((connection, transaction) =>
        {
            foreach (var operation in operations)
                DatabaseConnections.Execute(connection, transaction, """
                    UPDATE operation_journals SET phase='reverted' WHERE journal_id=(
                        SELECT initial_journal_id FROM operations WHERE operation_id=$0 AND status='accepted');
                    UPDATE operations SET status='completed' WHERE operation_id=$0 AND status='accepted';
                    """, Id(operation));
            return true;
        }, durable: false);
    }

    internal void CloseInterrupted()
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        if ((long)DatabaseConnections.Scalar(connection, $"SELECT EXISTS(SELECT 1 {Source} AND o.status='accepted');")! == 0) return;
        database.Write((writer, transaction) =>
        {
            DatabaseConnections.Execute(writer, transaction, $"""
                UPDATE operations SET status='completed' WHERE operation_id IN (SELECT o.operation_id {Source} AND o.status='accepted');
                """);
            return true;
        }, durable: false);
    }

    internal static (Guid RunId, Guid AttemptId, Guid JournalId, string? ReasonCode)? Read(
        SqliteConnection connection, SqliteTransaction transaction, Guid id)
    {
        using var command = DatabaseConnections.Command(connection, transaction, $"""
            SELECT json_extract(CAST(p.bytes AS TEXT),'$.runId'),json_extract(CAST(p.bytes AS TEXT),'$.attemptId'),j.journal_id,
                CASE WHEN j.phase='reverted' AND o.operation_id=j.operation_id THEN 'debug_execution_archive_failed' END
            {Source} AND o.operation_id=$0;
            """, Id(id));
        using var row = command.ExecuteReader();
        return row.Read() ? (Guid.ParseExact(row.GetString(0), "D"), Guid.ParseExact(row.GetString(1), "D"),
            Guid.ParseExact(row.GetString(2), "D"), row.IsDBNull(3) ? null : row.GetString(3)) : null;
    }

    internal static OperationIdentity Cancellation(Guid id, string subject, Guid start, Guid run, Guid attempt, bool waiting)
    {
        var kind = waiting ? ExecutionRetryCancellation.Kind : "execution.cancel";
        var bytes = Encoding.UTF8.GetBytes($"{kind}/{Id(start)}/{Id(run)}/{Id(attempt)}");
        return new(id, subject, Convert.ToHexStringLower(SHA256.HashData(bytes)), kind);
    }

    internal static ExecutionControlAcceptance Describe(OperationAcceptance acceptance, Guid run, Guid attempt, string kind) =>
        new(acceptance, run, attempt, kind switch
        {
            "execution.start" => "accepted",
            ExecutionRetryCancellation.Kind => "retry-declined",
            _ => "dispatch-closed"
        });

    private static string Id(Guid value) => value.ToString("D");
}
