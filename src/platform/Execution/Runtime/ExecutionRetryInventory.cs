using System.Text.Json;
using System.Globalization;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal static class ExecutionRetryInventory
{
    internal static RunBudgetObservation Terminal(SqliteConnection connection, SqliteTransaction transaction, AttemptReceipt receipt)
    {
        RunBudgetObservation? found = null;
        _ = RunBudgetRows.Read(connection, transaction, receipt.Facts.RunId, item =>
        { if (item.JournalId == receipt.JournalId && item.TerminalReceiptDigest == receipt.SourceReceiptDigest) found = item; });
        return found ?? throw RetryIntentCodec.Invalid();
    }

    internal static RetryDecision Decision(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        NexusPipeline.Platform.Serialization.Protocol.RunAttemptPlan attempt, NexusPipeline.Platform.Serialization.Protocol.ExecutionPlan total, AttemptReceipt receipt,
        RunBudgetObservation boundary, JsonElement journal)
    {
        if (RetryDecision.Classify(receipt.Facts) != AttemptOutcome.Interrupted) return new(false, "attempt_not_retryable", null);
        if (!ExecutionInvocationHistory.CanResume(total, journal, ExecutionInvocationHistory.Before(instance, database, contracts, attempt, total)))
            return new(false, "attempt_budget_exhausted", null);
        return RetryDecision.Evaluate(RetryIntentCodec.Policy(total),
            new(RetryDecision.Classify(receipt.Facts), WriterState.Stopped,
                receipt.Facts.Recovery is RecoveryOutcome.Restored or RecoveryOutcome.NotRequired, false, RetryHookEvidence.CanRetry(journal, total),
                receipt.Facts.Ordinal, boundary.ObservedAtUtc),
            new(boundary.ConsumedMilliseconds, boundary.TotalMilliseconds == 0 ? TimeSpan.MaxValue : TimeSpan.FromMilliseconds(boundary.TotalMilliseconds - boundary.ConsumedMilliseconds),
                boundary.ClockRegressed ? "clock_unknown" : null), boundary.ObservedAtUtc);
    }
}
