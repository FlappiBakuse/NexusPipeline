using NexusPipeline.Platform.Composition;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Records;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace NexusPipeline.Platform.Execution;

internal sealed class ExecutionRunReport(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
{
    internal ExecutionRunView ReadReport(Guid runId, Guid attemptId)
    {
        if (runId == Guid.Empty || attemptId == Guid.Empty || database.InstanceId != instance.InstanceId ||
            database.RuntimeRoot != instance.RuntimeRoot) throw Invalid();
        using var saved = Context(runId, attemptId);
        var blobs = new RuntimePayloadStore(instance, contracts);
        var main = saved.Results.Main;
        var lifecycle = StepResultCodec.Coverage(saved.Journal.Root, saved.Total).ToDictionary(item => item.StepId);
        var skipped = BindingSkipCodec.Read(saved.Journal.Root, saved.Total).Select(item => item.StepId).ToHashSet(StringComparer.Ordinal);
        var steps = saved.Total.Steps.Select(step =>
        {
            main.TryGetValue(step.StepId, out var history);
            var result = history?.Latest;
            StepEvidenceDocument? evidence = null;
            IReadOnlyList<AdapterTaskObservation> observations = [];
            if (result is not null)
            {
                var reader = new StepEvidenceReader(instance, database, contracts);
                var context = reader.ContextFromValidatedRead(result.Binding, saved.Registered, saved.Attempt, saved.Total, saved.Journal, "process");
                evidence = reader.ReadValidatedEvidence(result.Binding, result.Latest.Artifact, context, saved.Terminal).Document;
                observations = DailyAdapterEvidence.Project(blobs, step, evidence);
            }
            var tasks = step.Tasks.Select(task =>
            {
                var value = observations.FirstOrDefault(item => item.TaskId == task.TaskId);
                return new ExecutionTaskView(task.TaskId, task.Title, task.IsSelected, task.IsEnabled,
                    Array.AsReadOnly(task.Dependencies.ToArray()), value?.State.ToString().ToLowerInvariant() ?? "unknown", value?.ReasonCode)
                    { WorkflowRole = task.WorkflowRole ?? "business", TitleLocales = task.TitleLocales?.ToDictionary(pair => pair.Key, pair => pair.Value.GetString()!),
                        CompletionKind = value is null ? null : NexusPipeline.Platform.Extensions.TaskAdapterProtocol.WriteObservation(value).CompletionKind };
            }).ToArray();
            return new ExecutionStepView(step.StepId, step.ScriptId, step.UserId, step.BindingId,
                Array.AsReadOnly(step.DependsOn.ToArray()), skipped.Contains(step.StepId) ? "skipped" :
                    result is { IsCollected: true, Latest.Engine: not EngineOutcome.NotStarted } ? "collected" : "notExecuted", Array.AsReadOnly(tasks))
            {
                Engine = result?.Latest.Engine.ToString(), Business = result?.Latest.Business.ToString(),
                ReasonCode = lifecycle[step.StepId].NotDispatchedReason ??
                    (result?.Latest.Business == BusinessOutcome.Unverified && saved.Receipt.Facts.Lifecycle == LifecycleOutcome.Cancelled
                        ? DispatchIntentCodec.Reason : result?.Latest.ReasonCode),
                MaximumInvocations = checked((int)(step.MaximumAttempts ?? 1)),
                Invocations = history is null ? [] : history.Collected.Select(item =>
                        Invocation(item, ExecutionInvocationCodec.OrdinalForJob(saved.Journal.Root, step.StepId, item.Binding.JobName),
                            blobs, item == result ? evidence : null))
                    .OrderBy(item => item.Ordinal).ToArray()
            };
        }).ToArray();
        return new(saved.Receipt.OperationId, runId, attemptId, saved.Attempt.AttemptOrdinal,
            "committed", false, Array.AsReadOnly(steps))
        {
            Accounts = steps.Where(step => step.UserId is not null).GroupBy(step => step.UserId).Select(group =>
                new ExecutionAccountView(Guid.Parse(group.Key!), AccountRecordProjection.Facts(saved.Receipt.Facts, group))).ToArray()
        };
    }

    private ExecutionInvocationView Invocation(StepResultState item, int ordinal, RuntimePayloadStore blobs, StepEvidenceDocument? validated)
    {
        var binding = item.Binding;
        var document = validated ?? StepEvidenceCodec.Read(blobs, binding, item.Latest.Artifact);
        var closure = new JobClosureStore(instance, database, contracts).ReadForExecutionEvidence(
            binding.ParentJournalId, binding.WriterId, binding.JobName, binding.SessionId, document.Closure ?? throw Invalid()) ?? throw Invalid();
        if (closure.Root != document.Root) throw Invalid();
        return new(ordinal, item.Latest.Engine.ToString(), item.Latest.Business.ToString(), item.Latest.ReasonCode)
        {
            StartedAt = closure.Root is { } root ? new DateTimeOffset(root.CreatedAtUtc) : null,
            EndedAt = closure.ClosedAt,
            DurationMilliseconds = closure.WasExecuted ? closure.RunElapsedMilliseconds : null
        };
    }

    internal SavedContext Context(Guid runId, Guid attemptId)
    {
        RegisteredJournal registered;
        NexusPipeline.Core.Execution.AttemptReceipt receipt;
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
        using (var transaction = DatabaseConnections.BeginRead(connection))
        {
            receipt = AttemptReceiptStore.ReadInside(connection, transaction, attemptId) ?? throw Invalid();
            if (receipt.Facts.RunId != runId) throw Invalid();
            registered = OperationRecoveryStore.ReadInside(connection, transaction, receipt.JournalId);
            var source = ExecutionStartStore.Read(connection, transaction, receipt.OperationId);
            if (source.RunId != runId || source.JournalId != registered.JournalId || registered.Phase != JournalPhase.Committed)
                throw Invalid();
            transaction.Commit();
        }
        var history = AttemptPlanReadScope.HoldAttempt(instance, contracts, database, registered.JournalId);
        try
        {
            var metadata = database.AttemptReads?.Find(registered.JournalId)?
                .ReadPlanMetadata(registered, AttemptPreparedBinding.Reference(instance, registered));
            var attempt = metadata?.Plan ?? AttemptPreparedBinding.ReadPlan(instance, contracts, registered, null);
            var total = metadata?.Total ?? new ExecutionPlanCodec(instance, contracts, new(instance, contracts))
                .Read(AttemptPlanCodec.Reference(attempt.ExecutionPlan)).ReadWire();
            var journal = new OperationStateStore(instance, contracts).Read(registered.JournalId);
            if (journal.Revision != registered.Revision || journal.Phase != registered.Phase ||
                AttemptPreparedBinding.ExpectedReceipt(attempt, journal) != receipt) throw Invalid();
            return new(receipt, registered, attempt, total, journal) { History = history, Terminal = () => history.ReadTerminal(journal) };
        }
        catch { history.Dispose(); throw; }
    }

    internal sealed record SavedContext(NexusPipeline.Core.Execution.AttemptReceipt Receipt, RegisteredJournal Registered,
        RunAttemptPlan Attempt, ExecutionPlan Total, JournalDocument Journal) : IDisposable
    {
        internal AttemptPlanReadScope? History { get; init; }
        internal Func<JournalDocument?>? Terminal { get; init; }
        public void Dispose() => History?.Dispose();

        internal SavedResults Results { get; } = SavedResults.Read(Journal.Root, Total);
    }

    internal sealed record SavedStepResults(StepResultState Latest, StepResultState[] Collected);

    internal sealed record SavedResults(IReadOnlyDictionary<string, SavedStepResults> Main,
        IReadOnlyDictionary<(string StepId, string Role), HookResultIntent[]> Hooks)
    {
        internal static SavedResults Read(AttemptJournalView journal, ExecutionPlan total)
        {
            var views = ExecutionInvocationCodec.Views(journal);
            var main = views.SelectMany(view => StepResultCodec.Read(view, total)).GroupBy(item => item.Binding.StepId)
                .ToDictionary(group => group.Key, group => new SavedStepResults(group.Last(), group.Where(item => item.IsCollected)
                    .GroupBy(item => item.Binding.JobName).Select(invocation => invocation.Last()).ToArray()), StringComparer.Ordinal);
            var hooks = views.SelectMany(view => HookResultCodec.Read(view, total)).GroupBy(item => (item.StepId, item.Role))
                .ToDictionary(group => group.Key, group => group.GroupBy(item => item.Binding.JobName).Select(invocation => invocation.Last()).ToArray());
            return new(main, hooks);
        }
    }

    private static IOException Invalid() => new("record_log_execution_unbound");
}
