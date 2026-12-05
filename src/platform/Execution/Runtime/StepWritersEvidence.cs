using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal static class StepWritersEvidence
{
    [SupportedOSPlatform("windows")]
    internal static void RequireConfigurationStopped(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, Guid childJournalId, AttemptWriterState? verifiedParent)
    {
        Guid parentId; string stepId;
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT s.parent_journal_id,s.step_id,o.operation_kind FROM main.configuration_run_resources r " +
                "JOIN main.configuration_run_sessions s USING(session_id) JOIN main.operation_journals p ON p.journal_id=s.parent_journal_id " +
                "JOIN main.operations o ON o.operation_id=p.operation_id WHERE r.journal_id=$child;";
            command.Parameters.AddWithValue("$child", childJournalId.ToString("D"));
            using var row = command.ExecuteReader();
            if (!row.Read()) return;
            parentId = Guid.Parse(row.GetString(0)); stepId = row.GetString(1);
            if (row.GetString(2) != "execution.start") return;
            if (row.Read()) throw new IOException("execution_configuration_membership_unbound");
        }
        using var parentRead = AttemptPlanReadScope.HoldAttempt(instance, contracts, database, parentId);
        var registry = new OperationRecoveryStore(database).ReadSnapshot(parentId);
        var parent = registry.Journals.Single(item => item.JournalId == parentId);
        var expected = verifiedParent?.Journal;
        if (expected is not null && (expected.JournalId != parent.JournalId || expected.OperationId != parent.OperationId ||
            expected.Kind != parent.Kind || expected.Phase != parent.Phase || expected.Revision != parent.Revision ||
            expected.PlanPath != parent.PlanPath || expected.PlanDigest != parent.PlanDigest ||
            !expected.ResourceKeys.SequenceEqual(parent.ResourceKeys))) throw new IOException("execution_configuration_membership_unbound");
        var graph = verifiedParent is null ? AttemptPreparedBinding.ReadPlanGraph(instance, contracts, parent, database) : null;
        var attempt = verifiedParent?.Attempt ?? graph!.Plan;
        var child = registry.Journals.Single(item => item.JournalId == childJournalId);
        var total = verifiedParent?.Total ?? graph!.Total;
        var journals = new OperationStateStore(instance, contracts);
        var history = journals.ReadAllRevisions(parentId);
        var document = verifiedParent?.Latest ?? history[^1];
        using var parsed = new AttemptReadScope(history, total, null);
        if (!ExecutionInvocationCodec.Plans(document.Root, total, attempt).Any(item => item.StepId == stepId && item.Plan.RelativePath == child.PlanPath && item.Plan.Sha256 == child.PlanDigest))
            throw new IOException("execution_configuration_membership_unbound");
        PreviewDomainEvidence.RequireStopped(database,
            verifiedParent ?? AttemptWriterState.Read(instance, database, contracts, parentId), stepId);
        new CaptureEvidenceReader(instance, database, contracts).RequireResolvedForRecovery(parent, attempt, total,
            history, stepId);
        new TargetJobEvidence(instance, database, contracts, null).RequireResolved(document.Root, total, attempt.ExecutionPlan.Sha256, stepId);
        new ProviderLauncherEvidence(instance, database, contracts).RequireResolved(document.Root, total, attempt.ExecutionPlan.Sha256, stepId);
        new AndroidControlEvidence(instance, database, contracts, null).RequireStopped(document.Root, total, attempt.ExecutionPlan.Sha256, stepId);
        var jobs = WriterIntentCodec.ReadJobs(document.Root, total);
        var stepJobs = jobs.Where(item => item.StepId == stepId).ToArray();
        var primary = stepJobs.SingleOrDefault(item => item.Role == "process");
        var closures = new JobClosureStore(instance, database, contracts);
        var primaryClosure = primary is null ? null : ReadClosure(closures, parentId, primary);
        if (primaryClosure?.WasExecuted == true) ExecutionStepAdmission.RequireRequiredRoles(total, jobs, stepId, "process", document.Root);
        var input = total.Steps.Single(step => step.StepId == stepId);
        if (input.Hooks is { Count: > 0 })
        {
            var gate = new JournalEffectGate(database).Read(parentId);
            if (gate.State is not (EffectGateState.Entered or EffectGateState.Sealed))
                throw new IOException("execution_hook_dispatch_pending");
            var represented = GroupRoles(document.Root, total, stepId, stepJobs);
            if (gate.State == EffectGateState.Entered && !represented.SetEquals(ExecutionBindingRoles.Required(input))) throw new IOException("execution_hook_dispatch_pending");
        }
        HistoryReadScope.ReadDatabase(database, (connection, transaction) =>
        {
            ExecutionStepAdmission.RequireJobsInside(connection, transaction, parentId, WriterIntentCodec.ReadAllJobs(document.Root, total));
            return true;
        }, global::NexusPipeline.Platform.Storage.Sqlite.DatabaseDomain.Runtime);
        foreach (var job in stepJobs)
            _ = RequireStopped(job, job == primary ? primaryClosure : ReadClosure(closures, parentId, job));
    }

    [SupportedOSPlatform("windows")]
    internal static (StepWriterState[] Jobs, Dictionary<string, FrozenJobClosure> Closures) ReadStoppedGroup(RuntimeInstance instance, NexusStateDatabase database,
        ContractReader contracts, Guid parentId, string stepId)
    {
        var state = AttemptWriterState.Read(instance, database, contracts, parentId);
        var jobs = state.Jobs.Where(job => job.StepId == stepId).ToArray();
        var store = new JobClosureStore(instance, database, contracts);
        var closures = jobs.ToDictionary(job => job.JobName, job => RequireStopped(job, ReadClosure(store, parentId, job)), StringComparer.Ordinal);
        if (state.Gate.State == EffectGateState.Entered && !GroupRoles(state.Latest.Root, state.Total, stepId, jobs)
                .SetEquals(ExecutionBindingRoles.Required(state.Total.Steps.Single(step => step.StepId == stepId))))
            throw new IOException("configuration_group_dispatch_pending");
        return (jobs, closures);
    }

    private static HashSet<string> GroupRoles(JsonElement journal, ExecutionPlan total, string stepId, IEnumerable<StepWriterState> jobs)
    {
        var suppressed = BindingSuppressionCodec.Read(journal, total).SingleOrDefault(item => item.StepId == stepId);
        return jobs.Select(job => job.Role).Concat(suppressed?.Roles ?? [])
            .Concat(RetryHookCodec.ResolvedRoles(journal, total, stepId)).ToHashSet(StringComparer.Ordinal);
    }

    [SupportedOSPlatform("windows")]
    internal static void RequireStopped(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        Guid parentJournalId, IEnumerable<StepWriterState> jobs)
    {
        var closures = new JobClosureStore(instance, database, contracts);
        foreach (var job in jobs)
            _ = RequireStopped(job, ReadClosure(closures, parentJournalId, job));
    }

    private static FrozenJobClosure? ReadClosure(JobClosureStore closures, Guid parentId, StepWriterState job) =>
        closures.ReadForExecutionEvidence(parentId, job.WriterId, job.JobName, job.SessionId, null);

    [SupportedOSPlatform("windows")]
    private static FrozenJobClosure RequireStopped(StepWriterState job, FrozenJobClosure? closure)
    {
        if (closure is null) throw new IOException("writer_job_closure_missing");
        if (job.ClosedElapsedMilliseconds is null || closure.RunElapsedMilliseconds != job.ClosedElapsedMilliseconds ||
            WriterStopEvidence.ObserveJob(job.JobName, job.SessionId) == WriterState.Running ||
            closure.Family.Any(member => WriterStopEvidence.ObserveProcess(member) != WriterState.Stopped))
            throw new IOException("execution_step_writer_stop_unconfirmed");
        var creator = JournalWriterRegistration.CurrentWriter.Process;
        if (closure.Creator != creator && WriterStopEvidence.ObserveProcess(closure.Creator) != WriterState.Stopped)
            throw new IOException("execution_step_writer_owner_running");
        return closure;
    }
}
