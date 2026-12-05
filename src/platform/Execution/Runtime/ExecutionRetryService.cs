using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
public sealed class ExecutionRetryService(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
    InstanceLease lease, ExecutionAdmissionService admission, IAttemptTerminalObserver? terminalObserver,
    Func<bool>? automaticAllowed, RecoveryIndex? recovery, TimeProvider? timeProvider) : IExecutionRetryStore, IExecutionRetryAdmission
{
    private readonly ExecutionRunFinality _finality = new(instance, database, contracts);
    private readonly object _waitingGate = new();
    private DatabaseVersion? _waitingRevision;
    private IReadOnlyList<ExecutionRetryIntent> _waiting = [];

    public IPreparedExecutionRetry? Prepare(Guid runId, Guid previousAttemptId, DateTimeOffset now)
    {
        lease.VerifyHeld(instance);
        var value = ReadAfter(previousAttemptId);
        if (value is null) return null;
        if (value.Frozen.RunId != runId || now.Offset != TimeSpan.Zero) throw RetryIntentCodec.Invalid();
        return PreparedExecutionRetry.Capture(instance, database, contracts, lease, RetryIntentCodec.Identity(value).OperationId);
    }

    public IPreparedExecutionRetry? ReadWaiting(Guid runId)
    {
        lease.VerifyHeld(instance);
        foreach (var value in Waiting())
        {
            var id = RetryIntentCodec.Identity(value).OperationId;
            if (value.Frozen.RunId == runId)
                return PreparedExecutionRetry.Capture(instance, database, contracts, lease, id);
        }
        return null;
    }

    public IExecutionAdmissionReceipt Start(IPreparedExecutionRetry retry, DateTimeOffset now)
    {
        if (retry is not PreparedExecutionRetry actual) throw RetryIntentCodec.Invalid();
        lease.VerifyHeld(instance);
        return admission.StartRetry(actual, now);
    }

    public void Tick(DateTimeOffset now) => Tick(now, null);

    private void Tick(DateTimeOffset now, List<Task>? conflicts)
    {
        lease.VerifyHeld(instance);
        if (now.Offset != TimeSpan.Zero) throw RetryIntentCodec.Invalid();
        foreach (var value in Waiting())
        {
            if (automaticAllowed?.Invoke() == false) return;
            var id = RetryIntentCodec.Identity(value).OperationId;
            try
            {
                var budget = lease.RunBudgets.ReadWaitingBudget(database, value.Frozen.RunId);
                if (budget is { IsExhausted: false } && now < value.Frozen.NotBefore && now < value.Frozen.DeadlineUtc) continue;
                using var prepared = PreparedExecutionRetry.Capture(instance, database, contracts, lease, id);
                if (prepared.TimeBudget.Read().IsExhausted || now >= value.Frozen.DeadlineUtc)
                { Decline(value, "retry_budget_exhausted", now); continue; }
                _ = admission.StartRetry(prepared, now);
            }
            catch (ExecutionSelectionException failure) when (failure.Message is "execution_resource_conflict" or "execution_host_unavailable" or "execution_admission_inbox_full")
            { if (failure.AdmissionAvailable is { } available) conflicts?.Add(available); }
            catch (ConfigurationException failure) when (failure.Message is "configuration_revision_conflict" or
                "configuration_binding_revision_conflict" or "configuration_binding_missing")
            { Decline(value, "retry_sources_unavailable", now); }
            catch (IOException failure) when (failure.Message is "execution_retry_declined" or "execution_retry_already_accepted")
            { }
            catch (IOException failure) when (failure.Message is "execution_provider_activation_revoked" or
                "execution_extension_provider_unavailable" or "execution_provider_activation_changed" or "execution_provider_lock_changed")
            { Decline(value, "retry_authority_revoked", now); }
            catch (IOException failure) when (failure.Message is "execution_image_changed" or
                "execution_directory_changed" or "execution_physical_claims_changed")
            { Decline(value, "retry_sources_unavailable", now); }
            catch (IOException failure) when (failure.Message is "execution_retry_budget_continuity_unknown" or
                "execution_budget_continuity_unknown" or "execution_retry_budget_unverified")
            { Decline(value, "retry_budget_unknown", now); }
        }
    }

    public async Task RunAsync(CancellationToken stopping)
    {
        var clock = timeProvider ?? TimeProvider.System;
        var availability = new ChangeSignal();
        if (recovery is not null) recovery.Changed += Wake;
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var changed = database.OperationsChanged.Observe();
                var available = availability.Observe();
                DateTimeOffset? next = null;
                var wake = new List<Task> { changed, available };
                if (automaticAllowed?.Invoke() != false) next = CalculateNext(wake);
                await ChangeSignal.WaitForAnyAsync(wake, next, clock, stopping).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        finally { if (recovery is not null) recovery.Changed -= Wake; }

        DateTimeOffset? CalculateNext(List<Task> wake)
        {
            DateTimeOffset? next = null;
            try
            {
                var now = clock.GetUtcNow();
                if (Waiting().Count != 0) Tick(now, wake);
                foreach (var retry in Waiting())
                {
                    var frozen = retry.Frozen;
                    var budget = lease.RunBudgets.ReadWaitingBudget(database, frozen.RunId);
                    var expires = budget is { } measured && measured.Remaining < frozen.DeadlineUtc - now
                        ? now + measured.Remaining : frozen.DeadlineUtc;
                    var due = frozen.NotBefore > now && frozen.NotBefore < expires ? frozen.NotBefore : expires;
                    if (frozen.DeadlineUtc < due) due = frozen.DeadlineUtc;
                    if (next is null || due < next) next = due;
                }
            }
            catch (Microsoft.Data.Sqlite.SqliteException error) when (error.SqliteErrorCode is 5 or 6)
            { next = clock.GetUtcNow().AddSeconds(1); }
            return next;
        }

        void Wake() => availability.Pulse();
    }

    public NexusPipeline.Core.Operations.OperationAcceptance CancelWaiting(Guid operationId, string subject,
        Guid startOperationId, Guid runId, Guid attemptId, DateTimeOffset now)
    {
        lease.VerifyHeld(instance);
        var result = lease.PublishExecution(() => ExecutionRetryCancellation.Commit(database, operationId, subject,
            startOperationId, runId, attemptId, now));
        ReleaseIfFinal(runId);
        return result;
    }

    public void CancelWaiting(Guid runId, string subject, DateTimeOffset now)
    {
        lease.VerifyHeld(instance);
        lease.PublishExecution(() =>
        {
            ExecutionRetryIntent found;
            using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
            using (var transaction = DatabaseConnections.BeginRead(connection))
            {
                using var command = connection.CreateCommand(); command.Transaction = transaction;
                command.CommandText = "SELECT operation_id FROM main.execution_retry_intents WHERE run_id=$run ORDER BY next_ordinal DESC LIMIT 1;";
                command.Parameters.AddWithValue("$run", runId.ToString("D"));
                var id = command.ExecuteScalar() as string ?? throw new IOException("execution_retry_not_waiting");
                found = ExecutionRetryRows.Read(connection, transaction, Guid.ParseExact(id, "D"));
                if (found.SubjectId != subject) throw new IOException("execution_retry_subject_mismatch");
            }
            WriteDecline(found, "retry_run_cancelled", now);
            return true;
        });
        ReleaseIfFinal(runId);
    }

    private void Decline(ExecutionRetryIntent value, string reason, DateTimeOffset now)
    {
        lease.PublishExecution(() => { WriteDecline(value, reason, now); return true; });
        ReleaseIfFinal(value.Frozen.RunId);
    }

    private void WriteDecline(ExecutionRetryIntent value, string reason, DateTimeOffset now)
    {
        lease.VerifyHeld(instance);
        if (now.Offset != TimeSpan.Zero) throw RetryIntentCodec.Invalid();
        database.Write((connection, transaction) =>
        { ExecutionRetryOutcomes.DeclineInside(connection, transaction, value, reason, now); return true; }, false);
    }

    public void ReleaseIfFinal(Guid runId)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT attempt_id FROM main.attempt_receipts WHERE run_id=$run ORDER BY ordinal DESC LIMIT 1;";
        command.Parameters.AddWithValue("$run", runId.ToString("D"));
        if (command.ExecuteScalar() is not string id) return;
        var receipt = new AttemptReceiptStore(database).Read(Guid.ParseExact(id, "D")) ?? throw RetryIntentCodec.Invalid();
        if (_finality.IsFinal(receipt))
        {
            terminalObserver?.OnCommitted(receipt);
            lease.RunBudgets.ReleaseFinal(database, receipt, _finality);
        }
    }

    private IReadOnlyList<ExecutionRetryIntent> Waiting()
    {
        lock (_waitingGate)
        {
            var revision = DatabaseVersion.Read(database, null, DatabaseDomain.Runtime | DatabaseDomain.Records, null);
            if (_waitingRevision == revision) return _waiting;
            using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
            using var transaction = DatabaseConnections.BeginRead(connection);
            var values = ExecutionRetryRows.Waiting(connection, transaction)
                .Select(id => ExecutionRetryRows.Read(connection, transaction, id)).ToArray();
            // These bounded candidates carry no admission authority; due retries acquire fresh preparation.
            if (revision == DatabaseVersion.Read(database, null, DatabaseDomain.Runtime | DatabaseDomain.Records, null))
            { _waiting = values; _waitingRevision = revision; }
            return values;
        }
    }

    private ExecutionRetryIntent? ReadAfter(Guid attempt)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        return ExecutionRetryRows.After(connection, transaction, attempt);
    }
}
