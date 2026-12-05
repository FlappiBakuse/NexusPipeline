namespace NexusPipeline.Core.Execution;

public sealed class ExecutionAttemptCoordinator
{
    public async Task<AttemptReceipt> RunAsync(IExecutionAttemptSession session, CancellationToken hostStopping)
    {
        ArgumentNullException.ThrowIfNull(session);
        var stepIds = session.StepIds.ToArray();
        if (stepIds.Length is < 1 or > 4096 || stepIds.Any(string.IsNullOrWhiteSpace) ||
            stepIds.Distinct(StringComparer.Ordinal).Count() != stepIds.Length)
            throw new ArgumentException("execution_steps_invalid");
        try
        {
            session.PrepareConfigurationGroups();
            ExecutionStopReason? stop = null;
            try
            {
                foreach (var stepId in stepIds)
                {
                    stop = Stop(session, hostStopping);
                    if (stop is not null) break;
                    if (await session.TrySkipAsync(stepId).ConfigureAwait(false)) continue;
                    do
                    {
                        session.PrepareNextStep(stepId);
                        stop = Stop(session, hostStopping);
                        stop ??= await ExecutePreparedAsync(stepId).ConfigureAwait(false);
                    } while (stop is null && await session.TryRetryAsync(stepId).ConfigureAwait(false));
                    if (stop is not null) break;
                }
            }
            catch (OperationCanceledException) when (hostStopping.IsCancellationRequested)
            { stop = ExecutionStopReason.Interrupted; }

            async ValueTask<ExecutionStopReason?> ExecutePreparedAsync(string stepId)
            {
                session.EnterEffect(stepId);
                var reason = Validate(await session.ExecuteStepAsync(stepId, hostStopping).ConfigureAwait(false));
                if (reason is not null) return reason;
                await session.CollectStepAsync(stepId).ConfigureAwait(false);
                await session.RestoreStepAsync(stepId).ConfigureAwait(false);
                return Stop(session, hostStopping);
            }
            stop ??= Stop(session, hostStopping) ?? ExecutionStopReason.Completed;
            session.FreezeDispatch(stop.Value);
            await session.CollectRemainingAsync().ConfigureAwait(false);
            session.CloseUndispatched();
            if (session.HasEnteredEffect) session.MarkApplied();
            await session.RestoreRemainingAsync(stop.Value).ConfigureAwait(false);
            return session.Commit(stop.Value);
        }
        catch (Exception executionError)
        {
            try { await session.QuarantineFailureAsync().ConfigureAwait(false); }
            catch (Exception recoveryError) { throw new AggregateException("execution_recovery_failed", executionError, recoveryError); }
            throw;
        }
    }

    private static ExecutionStopReason? Stop(IExecutionAttemptSession session, CancellationToken hostStopping) =>
        Validate(session.ReadStopRequest()) ?? (hostStopping.IsCancellationRequested ? ExecutionStopReason.Interrupted : null);

    private static ExecutionStopReason? Validate(ExecutionStopReason? reason) => reason is null ||
        reason is ExecutionStopReason.Cancelled or ExecutionStopReason.Interrupted or ExecutionStopReason.TotalBudgetExhausted or ExecutionStopReason.TargetUnavailable
        ? reason : throw new InvalidOperationException("execution_stop_request_invalid");
}

public enum ExecutionStopReason { Completed, Cancelled, Interrupted, TotalBudgetExhausted, TargetUnavailable }

public interface IExecutionAttemptSession
{
    IReadOnlyList<string> StepIds { get; }
    bool HasEnteredEffect { get; }
    void PrepareConfigurationGroups();
    ExecutionStopReason? ReadStopRequest();
    ValueTask<bool> TrySkipAsync(string stepId) => ValueTask.FromResult(false);
    ValueTask<bool> TryRetryAsync(string stepId) => ValueTask.FromResult(false);
    void PrepareNextStep(string stepId);
    void EnterEffect(string stepId);
    Task<ExecutionStopReason?> ExecuteStepAsync(string stepId, CancellationToken hostStopping);
    Task CollectStepAsync(string stepId);
    Task RestoreStepAsync(string stepId);
    void FreezeDispatch(ExecutionStopReason reason);
    Task CollectRemainingAsync();
    void CloseUndispatched();
    void MarkApplied();
    Task RestoreRemainingAsync(ExecutionStopReason reason);
    AttemptReceipt Commit(ExecutionStopReason reason);
    Task QuarantineFailureAsync();
}
