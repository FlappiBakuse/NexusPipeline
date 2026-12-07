using System.Globalization;
using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Settings;

internal sealed class DebugHistoryReceipts : IDisposable
{
    private readonly SqliteCommand _insert;
    private readonly SqliteCommand _clearDirty;

    internal DebugHistoryReceipts(SqliteConnection connection, SqliteTransaction transaction)
    {
        // These receipts belong to published debug archives and have no executable start source.
        _insert = DatabaseConnections.Command(connection, transaction, """
            INSERT INTO operations(operation_id,subject_id,request_digest,operation_kind,status,created_at)
            VALUES($operation,'debug:fixture',$planDigest,'debug.history','completed',$started);
            INSERT INTO operation_journals VALUES($journal,$operation,'runAttempt','committed',1,$planPath,$planDigest,$started);
            UPDATE operations SET initial_journal_id=$journal WHERE operation_id=$operation;
            INSERT INTO journal_resources VALUES($journal,$resource);
            INSERT INTO attempt_receipts VALUES($attempt,$run,$ordinal,$journal,$operation,$planDigest,$terminal,
                $engine,$business,$lifecycle,$recovery,$reason);
            """);
        foreach (var name in new[] { "$operation", "$journal", "$attempt", "$run", "$planPath", "$planDigest", "$terminal", "$reason", "$started", "$resource" })
            _insert.Parameters.Add(name, SqliteType.Text);
        foreach (var name in new[] { "$ordinal", "$engine", "$business", "$lifecycle", "$recovery" })
            _insert.Parameters.Add(name, SqliteType.Integer);
        _clearDirty = DatabaseConnections.Command(connection, transaction, "DELETE FROM history_dirty_attempts WHERE run_id=$run;");
        _clearDirty.Parameters.Add("$run", SqliteType.Text);
    }

    internal void Index(RunSummary summary)
    {
        var run = summary.Record.FinalAttempt.RunId.ToString("D");
        _insert.Parameters["$run"].Value = run;
        _insert.Parameters["$resource"].Value = $"debug:run:{run}";
        foreach (var attempt in summary.Attempts)
        {
            var receipt = attempt.Receipt ?? throw new IOException("debug_history_receipt_missing");
            var facts = receipt.Facts;
            var started = summary.Display!.Attempts[facts.Ordinal - 1].StartedAt!.Value;
            _insert.Parameters["$operation"].Value = receipt.OperationId.ToString("D");
            _insert.Parameters["$journal"].Value = receipt.JournalId.ToString("D");
            _insert.Parameters["$attempt"].Value = facts.AttemptId.ToString("D");
            _insert.Parameters["$ordinal"].Value = facts.Ordinal;
            _insert.Parameters["$planPath"].Value = BlobReference.Plan(receipt.PlanDigest, 0).RelativePath;
            _insert.Parameters["$planDigest"].Value = receipt.PlanDigest;
            _insert.Parameters["$terminal"].Value = receipt.SourceReceiptDigest;
            _insert.Parameters["$engine"].Value = (int)facts.Engine;
            _insert.Parameters["$business"].Value = (int)facts.Business;
            _insert.Parameters["$lifecycle"].Value = (int)facts.Lifecycle;
            _insert.Parameters["$recovery"].Value = (int)facts.Recovery;
            _insert.Parameters["$reason"].Value = facts.ReasonCode;
            _insert.Parameters["$started"].Value = started.ToString("O", CultureInfo.InvariantCulture);
            _insert.ExecuteNonQuery();
        }
        _clearDirty.Parameters["$run"].Value = run;
        _clearDirty.ExecuteNonQuery();
    }

    public void Dispose()
    {
        _clearDirty.Dispose();
        _insert.Dispose();
    }
}
