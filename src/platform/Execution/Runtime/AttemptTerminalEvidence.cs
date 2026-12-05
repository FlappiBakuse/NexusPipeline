using NexusPipeline.Platform.Maintenance;
using System.Collections.Immutable;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal static class AttemptTerminalEvidence
{
    internal static void RequireHookResultsInside(SqliteConnection connection, SqliteTransaction transaction,
        AttemptWriterState state, JournalDocument document)
    {
        RetryHookProjection.RequireSavedInside(connection, transaction, state, document);
        var jobs = WriterIntentCodec.ReadJobs(document.Root, state.Total);
        var hooks = HookResultCodec.Read(document.Root, state.Total);
        var suppressed = BindingSuppressionCodec.Read(document.Root, state.Total);
        foreach (var item in suppressed.Where(item => item.DispatchOperationId is not null))
        {
            var close = ExecutionCancellationRows.Read(connection, transaction, state.Journal, state.Attempt);
            if (close is null || close.Identity.OperationId != item.DispatchOperationId || close.ReasonCode != item.ReasonCode)
                throw new IOException("execution_binding_suppression_unbound");
        }
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        foreach (var item in hooks)
        {
            var job = jobs.Single(job => job.StepId == item.StepId && job.Role == item.Role);
            command.Parameters.Clear(); command.Parameters.AddWithValue("$journal", state.Journal.JournalId.ToString("D"));
            command.Parameters.AddWithValue("$writer", job.WriterId.ToString("D")); command.Parameters.AddWithValue("$job", job.JobName);
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.journal_writer_job_closures WHERE journal_id=$journal AND writer_id=$writer AND job_name=$job);";
            if ((long)command.ExecuteScalar()! != 1) throw new IOException("writer_job_closure_missing");
        }
    }

    internal static ImmutableArray<ExecutionStepFact> Steps(AttemptWriterState state) =>
        StepResultCodec.CompletedFacts(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256);

    internal static void RequireArtifacts(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        AttemptWriterState state)
    {
        if (OperatingSystem.IsWindows()) PreviewDomainEvidence.RequireStopped(database, state, null);
        _ = new TargetJobEvidence(instance, database, contracts, null).RequireAll(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256);
        _ = new ProviderLauncherEvidence(instance, database, contracts).RequireAll(state, verifyContents: true);
        _ = new PcStageEvidence(instance, database, contracts, null).RequireAll(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256);
        var android = new AndroidResultEvidence(instance, database, contracts, null);
        foreach (var startup in AndroidStartupCodec.Read(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256))
            _ = android.RequireStartup(state, startup, verifyContent: true);
        foreach (var collected in AndroidCollectedCodec.Read(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256))
            _ = android.RequireCollected(state, collected, verifyContent: true);
        if (OperatingSystem.IsWindows())
            foreach (var step in state.Total.Steps.Where(step => step.Target?.Kind == "android"))
                new AndroidControlEvidence(instance, database, contracts, null)
                    .RequireStopped(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256, step.StepId);
        if (OperatingSystem.IsWindows())
            foreach (var capture in ExecutionCaptureCodec.Read(state.Latest.Root, state.Total, state.Attempt.ExecutionPlan.Sha256).Where(value => value.Result is not null))
                new CaptureEvidenceReader(instance, database, contracts).RequireResolvedForRecovery(state.Journal, state.Attempt, state.Total,
                    new OperationStateStore(instance, contracts).ReadAllRevisions(state.Journal.JournalId), capture.Binding.Primary.StepId);
        _ = new RetryHookEvidence(instance, database, contracts).RequireAll(state.Attempt, state.Total, state.Latest.Root, verifyContents: true);
        foreach (var hook in HookResultCodec.Read(state.Latest.Root, state.Total))
        {
            var read = new HookEvidenceReader(instance, database, contracts).Read(hook.Binding, hook.Role, hook.Artifact, true);
            if (read.Engine != hook.Engine || read.ReasonCode != hook.ReasonCode) throw new IOException("execution_hook_evidence_unbound");
        }
        foreach (var result in StepResultCodec.Read(state.Latest.Root, state.Total))
        {
            var read = new StepEvidenceReader(instance, database, contracts).Read(result.Binding, result.Latest.Artifact, result.IsCollected);
            if (read.Artifact != result.Latest.Artifact || read.Engine != result.Latest.Engine || read.Business != result.Latest.Business ||
                read.Generation != result.Latest.Generation || read.ReasonCode != result.Latest.ReasonCode)
                throw new IOException("execution_step_evidence_unbound");
        }
    }

    internal static void RequireStopped(NexusStateDatabase database, Guid journalId)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var observed = new JournalWriterStore(database).ObserveForCurrentExecutor(journalId, null);
        if (!observed.IsComplete || observed.State != WriterState.Stopped) throw new IOException("attempt_writer_stop_unconfirmed");
    }

    internal static void RequireCollected(NexusStateDatabase database, AttemptWriterState state)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        RequireCollectedInside(connection, transaction, state, state.Latest); transaction.Commit();
    }

    internal static void RequireCollectedInside(SqliteConnection connection, SqliteTransaction transaction,
        AttemptWriterState state, JournalDocument document)
    {
        if (!state.IsExecutionStart || state.Gate.State != EffectGateState.Entered ||
            DispatchIntentCodec.Read(document.Root, state.Total) is null) throw new IOException("attempt_workers_uncollected");
        TargetJobProjection.RequireResolved(state, document, null);
        ProviderLauncherCodec.RequireResolved(document.Root, state.Total, state.Attempt.ExecutionPlan.Sha256, null);
        AndroidCollectedCodec.RequireResolved(document.Root, state.Total, state.Attempt.ExecutionPlan.Sha256, null);
        ExecutionCaptureCodec.RequireResolved(document.Root, state.Total, state.Attempt.ExecutionPlan.Sha256, null);
        PreviewDomainCodec.RequireResolved(document.Root, state.Total, state.Attempt.ExecutionPlan.Sha256, null);
        var jobs = WriterIntentCodec.ReadAllJobs(document.Root, state.Total);
        var primary = WriterIntentCodec.Read(document.Root, state.Total);
        var results = StepResultCodec.Read(document.Root, state.Total);
        if (StepResultCodec.Coverage(document.Root, state.Total).Any(item => item.Kind is not (StepCompletionKind.Collected or StepCompletionKind.NotDispatched)) ||
            results.Length != primary.Length || results.Any(result => !result.IsCollected) ||
            jobs.Any(job => job.ClosedElapsedMilliseconds is null)) throw new IOException("attempt_workers_uncollected");
        ExecutionStepAdmission.RequireUndispatchedInside(connection, transaction, state, document);
        RequireHookResultsInside(connection, transaction, state, document);
        _ = ExecutionCancellationRows.Read(connection, transaction, state.Journal, state.Attempt) ?? throw new IOException("execution_dispatch_open");
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT count(*) FROM main.journal_writer_jobs WHERE journal_id=$journal;";
        command.Parameters.AddWithValue("$journal", state.Journal.JournalId.ToString("D"));
        if ((long)command.ExecuteScalar()! != jobs.Length) throw new IOException("execution_writer_jobs_unbound");
        foreach (var job in jobs)
        {
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.journal_writer_job_closures c JOIN main.journal_writer_jobs b " +
                "ON b.journal_id=c.journal_id AND b.writer_id=c.writer_id AND b.job_name=c.job_name " +
                "WHERE c.journal_id=$journal AND c.writer_id=$writer AND c.job_name=$job AND b.session_id=$session);";
            command.Parameters.AddWithValue("$writer", job.WriterId.ToString("D")); command.Parameters.AddWithValue("$job", job.JobName);
            command.Parameters.AddWithValue("$session", job.SessionId);
            if ((long)command.ExecuteScalar()! != 1) throw new IOException("writer_job_closure_missing");
            foreach (var key in new[] { "$writer", "$job", "$session" }) command.Parameters.RemoveAt(key);
        }
    }

    internal static void RequireRestoredInside(SqliteConnection connection, SqliteTransaction transaction, AttemptWriterState state,
        bool requireCompletedGroups, bool allowUnregistered, string? stepId)
    {
        if (!IsRestoredInside(connection, transaction, state, requireCompletedGroups, allowUnregistered, stepId))
            throw new IOException("attempt_configuration_not_restored");
    }

    internal static bool IsRestoredInside(SqliteConnection connection, SqliteTransaction transaction, AttemptWriterState state,
        bool requireCompletedGroups, bool allowUnregistered, string? stepId)
    {
        var references = ExecutionInvocationCodec.Plans(state.Latest.Root, state.Total, state.Attempt)
            .Where(child => stepId is null || child.StepId == stepId).Select(child =>
            {
                var undispatched = BindingSkipCodec.Read(state.Latest.Root, state.Total).Any(item => item.StepId == child.StepId) ||
                    StepResultCodec.ReadUndispatched(state.Latest.Root, state.Total)?.StepIds.Contains(child.StepId) == true;
                return (child.StepId, Reference: AttemptPlanCodec.Reference(child.Plan), MayBeUnregistered: allowUnregistered || undispatched);
            });
        return ConfigurationRunInventory.IsRestoredInside(connection, transaction, state.Journal, references, requireCompletedGroups, stepId);
    }
}
