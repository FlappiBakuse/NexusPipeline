using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Globalization;
using System.Runtime.Versioning;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
public sealed class ExecutionRecordProjection(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
    InstanceLease lease, ExecutionRunFinality finality) : IAttemptTerminalObserver
{
    public void OnCommitted(AttemptReceipt receipt)
    {
        lease.VerifyHeld(instance);
        finality.RequireDatabase(database);
        if (IsInitialization(receipt)) { ClearDirty(receipt.Facts.RunId); return; }
        new LogCatalogProjection(instance, database, contracts, lease).OnCommitted(receipt);
        if (!finality.IsFinal(receipt)) return;
        Publish(receipt, new ExecutionRecordWitness(instance, database, contracts).Read(receipt, null));
    }

    public void ReconcileStopped(AttemptReceipt receipt)
    {
        lease.VerifyHeld(instance);
        finality.RequireDatabase(database);
        if (finality.IsFinal(receipt)) { OnCommitted(receipt); return; }
        if (IsInitialization(receipt)) { ClearDirty(receipt.Facts.RunId); return; }
        new LogCatalogProjection(instance, database, contracts, lease).OnCommitted(receipt);
        var timing = RecoveredRecordTiming.Capture(instance, database, contracts, receipt);
        Publish(receipt, new ExecutionRecordWitness(instance, database, contracts).Read(receipt, timing));
    }

    public Guid? ReconcileStoppedPage(Guid? after, int maximum)
    {
        lease.VerifyHeld(instance);
        if (maximum is < 1 or > 200 || after == Guid.Empty) throw new ArgumentOutOfRangeException(nameof(maximum));
        var attempts = new List<Guid>();
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT a.attempt_id FROM main.operations o CROSS JOIN main.attempt_receipts a ON a.journal_id=o.initial_journal_id " +
                "WHERE o.execution_history_pending=1 AND a.attempt_id>$after " +
                "AND NOT EXISTS(SELECT 1 FROM main.operations n WHERE n.execution_run_id=a.run_id AND n.execution_attempt_ordinal>a.ordinal) " +
                "AND NOT EXISTS(SELECT 1 FROM main.pending_retries i " +
                "WHERE i.previous_attempt_id=a.attempt_id AND i.outcome_operation_id IS NULL) ORDER BY a.attempt_id LIMIT $limit;";
            command.Parameters.AddWithValue("$after", after?.ToString("D") ?? "");
            command.Parameters.AddWithValue("$limit", maximum);
            using var rows = command.ExecuteReader();
            while (rows.Read()) attempts.Add(Guid.ParseExact(rows.GetString(0), "D"));
        }
        foreach (var id in attempts)
            ReconcileStopped(new AttemptReceiptStore(database).Read(id) ?? throw new IOException("record_recovery_receipt_missing"));
        return attempts.Count == maximum ? attempts[^1] : null;
    }

    private bool IsInitialization(AttemptReceipt receipt)
    {
        var bound = AttemptPreparedBinding.Read(instance, contracts, database, receipt.JournalId, null);
        if (bound.Plan.OperationId != receipt.OperationId.ToString("D") ||
            bound.Plan.AttemptId != receipt.Facts.AttemptId.ToString("D") ||
            new AttemptReceiptStore(database).Read(receipt.Facts.AttemptId) != receipt)
            throw new IOException("record_execution_source_unbound");
        return ProjectInitializationPlan.IsInitialization(bound.Total);
    }

    private void Publish(AttemptReceipt receipt, CompletedRunRecord record)
    {
        var bindings = BindingRecordProjection.Capture(instance, database, contracts, receipt.Facts.RunId, receipt.Facts.AttemptId);
        lease.PublishExecution(() =>
        {
            var summary = RunSummaryArchive.Capture(instance, database, contracts, receipt, record, bindings);
            var relative = RunSummaryArchive.Publish(instance, summary);
            database.Write((connection, transaction) =>
            {
                ExecutionRecordWitness.RequireFinalInside(connection, transaction, receipt);
                RunSummaryArchive.Index(connection, transaction, summary, relative);
                ClearDirtyInside(connection, transaction, receipt.Facts.RunId);
                return true;
            }, false);
        });
    }

    private void ClearDirty(Guid run) => database.Write((connection, transaction) =>
    { ClearDirtyInside(connection, transaction, run); return true; }, false);

    private static void ClearDirtyInside(SqliteConnection connection, SqliteTransaction transaction, Guid run)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            UPDATE main.operations SET execution_history_pending=0 WHERE execution_history_pending=1
            AND operation_id IN (SELECT operation_id FROM main.attempt_receipts WHERE run_id=$0);
            """, run.ToString("D"));
        command.ExecuteNonQuery();
    }

    internal static bool RequireRecoveredRecord(RuntimeInstance instance, NexusStateDatabase database,
        ContractReader contracts, AttemptReceipt receipt)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT end_time_kind FROM main.run_records WHERE run_id=$run;";
        command.Parameters.AddWithValue("$run", receipt.Facts.RunId.ToString("D"));
        command.Parameters.AddWithValue("$run", receipt.Facts.RunId.ToString("D"));
        if (command.ExecuteScalar() is not long kind || kind != (int)EndTimeKind.ReconciledTerminalObservation) return false;
        var timing = RecoveredRecordTiming.Capture(instance, database, contracts, receipt);
        var expected = new ExecutionRecordWitness(instance, database, contracts).Read(receipt, timing);
        using var transaction = DatabaseConnections.BeginRead(connection);
        RunRecordStore.RequirePublishedInside(connection, transaction, expected);
        return true;
    }
}

internal static class AccountRecordProjection
{
    internal static AttemptFacts Facts(AttemptFacts run, IEnumerable<ExecutionStepView> steps)
    {
        var selected = steps.OrderBy(step => Rank(step.Business)).ThenBy(step => step.StepId, StringComparer.Ordinal).First();
        var collected = BindingRecordProjection.IsCollected(selected);
        var engine = collected && Enum.TryParse<EngineOutcome>(selected.Engine, out var rawEngine) ? rawEngine : EngineOutcome.NotStarted;
        var business = collected && Enum.TryParse<BusinessOutcome>(selected.Business, out var rawBusiness) ? rawBusiness : BusinessOutcome.Unverified;
        var lifecycle = business == BusinessOutcome.Cancelled || business == BusinessOutcome.Unverified && run.Lifecycle == LifecycleOutcome.Cancelled
            ? LifecycleOutcome.Cancelled : business == BusinessOutcome.Unverified && run.Lifecycle == LifecycleOutcome.Interrupted ? LifecycleOutcome.Interrupted :
                collected ? LifecycleOutcome.Completed : LifecycleOutcome.Skipped;
        return run with { Engine = engine, Business = business, Lifecycle = lifecycle,
            ReasonCode = lifecycle is LifecycleOutcome.Cancelled or LifecycleOutcome.Interrupted ? run.ReasonCode : selected.ReasonCode ?? run.ReasonCode };
    }

    private static int Rank(string? business) => business switch
    { "Failed" => 0, "Partial" => 1, "Cancelled" => 2, null or "Unverified" => 3, "Succeeded" => 5, _ => 4 };
}

internal static class BindingRecordProjection
{
    internal static bool IsCollected(ExecutionStepView step) => step.Phase is "collected" or "restored";

    internal static IReadOnlyList<ExecutionStepView> Capture(RuntimeInstance instance, NexusStateDatabase database,
        ContractReader contracts, Guid runId, Guid attemptId)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.run_records WHERE run_id=$run);";
        command.Parameters.AddWithValue("$run", runId.ToString("D"));
        if ((long)command.ExecuteScalar()! != 0) return [];
        var reports = new ExecutionRunReport(instance, database, contracts);
        var final = reports.ReadReport(runId, attemptId).Steps;
        if (final.Where(step => step.BindingId is not null).All(step => step.Phase == "collected"))
            return final.Where(step => step.BindingId is not null).ToArray();
        command.CommandText = "SELECT attempt_id FROM main.attempt_receipts WHERE run_id=$run AND ordinal < " +
            "(SELECT ordinal FROM main.attempt_receipts WHERE attempt_id=$attempt) ORDER BY ordinal DESC LIMIT 99;";
        command.Parameters.AddWithValue("$attempt", attemptId.ToString("D"));
        var earlier = new List<Guid>();
        using (var rows = command.ExecuteReader()) while (rows.Read()) earlier.Add(Guid.Parse(rows.GetString(0)));
        return Select(final, earlier.Select(previous => reports.ReadReport(runId, previous).Steps));
    }

    internal static IReadOnlyList<ExecutionStepView> Select(IReadOnlyList<ExecutionStepView> final,
        IEnumerable<IReadOnlyList<ExecutionStepView>> earlier, bool includeUnbound = false)
    {
        var selected = final.Where(step => includeUnbound || step.BindingId is not null)
            .ToDictionary(step => step.StepId, StringComparer.Ordinal);
        if (selected.Values.All(IsCollected)) return selected.Values.ToArray();
        foreach (var steps in earlier)
        {
            foreach (var step in steps.Where(step => (includeUnbound || step.BindingId is not null) && IsCollected(step)))
                if (selected.TryGetValue(step.StepId, out var current) && !IsCollected(current) &&
                    step.UserId == current.UserId && step.ScriptId == current.ScriptId &&
                    (!includeUnbound || step.BindingId == current.BindingId)) selected[step.StepId] = step;
            if (selected.Values.All(IsCollected)) break;
        }
        return selected.Values.ToArray();
    }

    internal static IEnumerable<ExecutionStepView> Latest(IReadOnlyList<ExecutionStepView> steps) =>
        steps.Where(step => step.BindingId is not null).GroupBy(step => step.BindingId)
            .Select(group => group.OrderBy(item => Rank(Tone(item))).ThenBy(item => item.StepId, StringComparer.Ordinal).First());

    internal static string Reason(ExecutionStepView step) => IsCollected(step) && step.Tasks.Count > 0 ? "latest" : "no_task_report";

    internal static string Tone(ExecutionStepView step) => step.Business switch
    {
        "Failed" => "bad", "Partial" => "warn", "Succeeded" => "ok", _ => "muted"
    };
    private static int Rank(string tone) => tone switch { "bad" => 0, "warn" => 1, "muted" => 2, _ => 3 };
}

[SupportedOSPlatform("windows")]
internal sealed record RecoveredRecordTiming(DateTimeOffset ObservedAtUtc, long? CheckpointMilliseconds)
{
    internal static RecoveredRecordTiming Capture(RuntimeInstance instance, NexusStateDatabase database,
        ContractReader contracts, AttemptReceipt receipt)
    {
        var bound = AttemptPreparedBinding.Read(instance, contracts, database, receipt.JournalId, null);
        var physical = new OperationStateStore(instance, contracts).Read(receipt.JournalId);
        if (!bound.IsExecutionStart || physical.Phase != JournalPhase.Committed ||
            AttemptPreparedBinding.ExpectedReceipt(bound.Plan, physical) != receipt) throw Invalid();
        AttemptTerminalEvidence.RequireStopped(database, receipt.JournalId);
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        ExecutionRecordWitness.RequireFinalInside(connection, transaction, receipt);
        var source = ExecutionStartStore.Read(connection, transaction, receipt.OperationId);
        ExecutionStartStore.RequireAttempt(source, bound.Plan);
        using var checkpoint = DatabaseConnections.Command(connection, transaction, """
            SELECT MAX(o.execution_elapsed_ms) FROM main.attempt_receipts a
            JOIN main.operations o ON o.operation_id=a.operation_id WHERE a.run_id=$0 AND a.ordinal<=$1;
            """, receipt.Facts.RunId.ToString("D"), receipt.Facts.Ordinal);
        var observed = DateTimeOffset.Parse(physical.Root.GetProperty("updatedAt").GetString()!, CultureInfo.InvariantCulture);
        if (observed == default || observed.Offset != TimeSpan.Zero) throw Invalid();
        // A stopped owner cannot reconstruct the uncheckpointed monotonic tail from UTC timestamps.
        return new(observed, checkpoint.ExecuteScalar() is long elapsed ? elapsed : null);
    }

    private static IOException Invalid() => new("record_recovered_closure_unbound");
}

[SupportedOSPlatform("windows")]
internal sealed class ExecutionRecordWitness(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
{
    internal CompletedRunRecord Read(AttemptReceipt receipt, RecoveredRecordTiming? recovery)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        RequireFinalInside(connection, transaction, receipt);
        var source = ExecutionStartStore.Read(connection, transaction, receipt.OperationId);
        var original = ExecutionStartStore.Original(connection, transaction, source);
        var journal = OperationRecoveryStore.ReadInside(connection, transaction, receipt.JournalId);
        var attempt = AttemptPreparedBinding.ReadPlan(instance, contracts, journal, null);
        ExecutionStartStore.RequireAttempt(source, attempt);
        var total = new ExecutionPlanCodec(instance, contracts, new(instance, contracts))
            .Read(AttemptPlanCodec.Reference(attempt.ExecutionPlan)).ReadWire();
        if (total.RunId != receipt.Facts.RunId.ToString("D")) throw Invalid();
        var (automation, user) = original.Request.Target switch
        {
            QueueTarget queue when total.QueueId == queue.QueueId.ToString("D") => (queue.QueueId, (Guid?)null),
            ScriptTarget script when total.Steps.All(step => step.ScriptId == script.ScriptId.ToString("D")) =>
                (script.ScriptId, total.Selection.Select(item => item.UserId).Distinct(StringComparer.Ordinal).ToArray() is [var only]
                    ? Guid.ParseExact(only, "D") : (Guid?)null),
            ScriptUserTarget selected when total.Steps.All(step => step.ScriptId == selected.ScriptId.ToString("D") &&
                step.UserId == selected.UserId.ToString("D")) => (selected.ScriptId, (Guid?)selected.UserId),
            BindingTarget binding => Binding(binding.BindingId),
            _ => throw Invalid()
        };
        var terminal = AttemptTiming.Read(connection, transaction, receipt.OperationId);
        var ended = recovery?.ObservedAtUtc ?? terminal?.EndedAt ?? throw Invalid();
        var retry = ExecutionRetryRows.After(connection, transaction, receipt.Facts.AttemptId);
        if (retry is not null)
        {
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "SELECT o.created_at FROM main.pending_retries d JOIN main.operations o ON o.operation_id=d.outcome_operation_id WHERE d.operation_id=$retry;";
            command.Parameters.AddWithValue("$retry", RetryIntentCodec.Identity(retry).OperationId.ToString("D"));
            var closed = DateTimeOffset.ParseExact(command.ExecuteScalar() as string ?? throw Invalid(), "O",
                System.Globalization.CultureInfo.InvariantCulture);
            if (closed.Offset != TimeSpan.Zero) throw Invalid();
            if (closed > ended) ended = closed;
        }
        var record = new CompletedRunRecord(automation, user, ended, recovery is null ? terminal!.ElapsedMilliseconds : recovery.CheckpointMilliseconds,
            receipt.Facts, recovery is null ? retry is null ? RecordDurationKind.Measured : RecordDurationKind.CheckpointLowerBound
                : recovery.CheckpointMilliseconds.HasValue ? RecordDurationKind.CheckpointLowerBound : RecordDurationKind.Unknown,
            recovery is null ? retry is null ? EndTimeKind.MeasuredTerminal : EndTimeKind.DeclinedRetryObservation
                : EndTimeKind.ReconciledTerminalObservation);
        record.Validate();
        return record;

        (Guid, Guid?) Binding(Guid bindingId)
        {
            var selected = total.Selection.SingleOrDefault(item => item.BindingId == bindingId.ToString("D")) ?? throw Invalid();
            if (total.Selection.Count != 1) throw Invalid();
            return (Guid.ParseExact(selected.ScriptId, "D"), Guid.ParseExact(selected.UserId, "D"));
        }
    }

    internal static void RequireFinalInside(SqliteConnection connection, SqliteTransaction transaction, AttemptReceipt receipt)
    {
        if (AttemptReceiptStore.ReadInside(connection, transaction, receipt.Facts.AttemptId) != receipt) throw Invalid();
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.operations WHERE execution_run_id=$run AND execution_attempt_ordinal>$ordinal);";
        command.Parameters.AddWithValue("$run", receipt.Facts.RunId.ToString("D"));
        command.Parameters.AddWithValue("$ordinal", receipt.Facts.Ordinal);
        if ((long)command.ExecuteScalar()! != 0) throw Invalid();
        var next = ExecutionRetryRows.After(connection, transaction, receipt.Facts.AttemptId);
        if (next is not null && ExecutionRetryOutcomes.ReadReason(connection, transaction, next) is null) throw Invalid();
    }

    private static IOException Invalid() => new("record_execution_source_unbound");
}
