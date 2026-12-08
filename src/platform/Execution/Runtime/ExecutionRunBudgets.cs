using System.Globalization;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed class ExecutionRunBudgets
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, Run> _runs = [];

    internal DateTimeOffset? PreparedAt(Guid runId)
    {
        lock (_gate) return _runs.GetValueOrDefault(runId)?.PreparedAt;
    }

    internal ExecutionTimeBudget PrepareScheduled(Guid runId, ExecutionPlanDraft draft, TimeProvider clock,
        long startedTimestamp, DateTimeOffset preparedAt, Action markPrepared)
    {
        var plan = draft.ReadPlan()?.ReadWire() ?? throw new ExecutionSelectionException(draft.Explanation.ReasonCode);
        lock (_gate)
        {
            if (_runs.TryGetValue(runId, out var run)) return run.Budget;
            var budget = new ExecutionTimeBudget(clock, startedTimestamp, TimeSpan.FromSeconds(plan.Budget.TotalTimeoutSeconds),
                DateTimeOffset.Parse(plan.RetryPolicy.DeadlineUtc, CultureInfo.InvariantCulture), default);
            markPrepared();
            _runs.Add(runId, new(budget, preparedAt));
            return budget;
        }
    }

    internal void Accept(PreparedExecutionAdmission prepared, ResourceOperationLease root, ResourceLeaseManager resources)
    {
        var runId = Guid.Parse(prepared.Total.Plan.ReadWire().RunId);
        lock (_gate)
        {
            if (!_runs.TryGetValue(runId, out var run))
                _runs.Add(runId, run = new(prepared.TimeBudget, prepared.FirstPreparedAtUtc));
            if (!ReferenceEquals(run.Budget, prepared.TimeBudget)) throw new IOException("execution_budget_unbound");
            run.Admission ??= root.AcceptRun(resources, prepared.Identity.OperationId, runId);
            if (!run.Admission.IsActive) throw new IOException("execution_run_inactive");
        }
    }

    internal ExecutionTimeBudget ForRetry(Guid runId)
    {
        lock (_gate) return RequireRun(runId).Budget;
    }

    internal AcceptedExecutionRun Continue(Guid runId)
    {
        lock (_gate)
        {
            var admission = RequireRun(runId).Admission;
            return admission is { IsActive: true } ? admission : throw new IOException("execution_run_inactive");
        }
    }

    internal ExecutionBudgetSnapshot? ReadWaiting(Guid runId)
    {
        lock (_gate) return _runs.GetValueOrDefault(runId)?.Budget.Read();
    }

    internal void Release(Guid runId)
    {
        Run? removed;
        lock (_gate) _runs.Remove(runId, out removed);
        removed?.Admission?.Dispose();
    }

    internal void Close()
    {
        Run[] held;
        lock (_gate) { held = _runs.Values.ToArray(); _runs.Clear(); }
        foreach (var run in held) run.Admission?.Dispose();
    }

    private Run RequireRun(Guid runId) => _runs.GetValueOrDefault(runId) ??
        throw new IOException("execution_retry_budget_continuity_unknown");

    private sealed record Run(ExecutionTimeBudget Budget, DateTimeOffset PreparedAt)
    {
        internal AcceptedExecutionRun? Admission { get; set; }
    }
}
