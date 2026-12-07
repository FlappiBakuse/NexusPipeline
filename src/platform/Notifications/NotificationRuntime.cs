using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage.Sqlite;
using CoreSubmission = NexusPipeline.Core.Notifications.NotificationSubmission;
using ExtensionManifest = NexusPipeline.Extensibility.Protocol.ExtensionManifest;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Notifications;

[SupportedOSPlatform("windows")]
public sealed class NotificationRuntime : IAttemptTerminalObserver, IAsyncDisposable, IWorkNotificationPorts
{
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly ContractReader _contracts;
    private readonly InstanceLease _lease;
    private readonly ResourceLeaseManager _resources;
    private readonly RecoveryIndex _recovery;
    private readonly ExecutionRecordProjection _records;
    private readonly ExecutionNotificationRegistration _registration;
    private readonly NotificationDeliveryService _delivery;
    private readonly NotificationSender _sender;
    private readonly TaskTestService _tests;
    private readonly QueueActivityOwner _activity;
    private readonly NotificationRuntimeQueue _queue;
    private readonly CancellationTokenSource _stopping = new();
    private readonly ChangeSignal _wake = new();
    private Task _worker = Task.CompletedTask;
    private Guid? _sendingAfter;
    private bool _registrationPending;
    private int _started, _disposed, _stepping;
    private Task? _resourceReleased;
    private bool _madeProgress;
    internal Func<bool>? AutomaticAllowed { get; set; }
    public string? FailureCode { get; private set; }
    internal bool HasPendingActivity => _activity.IsActive;

    public NotificationRuntime(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, InstanceLease lease,
        ResourceLeaseManager resources, RecoveryIndex recovery, SecretFieldService secrets)
        : this(instance, database, contracts, lease, resources, recovery, secrets, null) { }

    internal NotificationRuntime(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, InstanceLease lease,
        ResourceLeaseManager resources, RecoveryIndex recovery, SecretFieldService secrets, NotificationWebhookEndpoints? endpoints)
    {
        lease.VerifyHeld(instance);
        if (!resources.UsesRecoveryIndex(recovery)) throw new IOException("notification_recovery_owner_unbound");
        _instance = instance; _database = database; _contracts = contracts; _lease = lease; _resources = resources; _recovery = recovery;
        var finality = new ExecutionRunFinality(instance, database, contracts);
        _records = new(instance, database, contracts, lease, finality);
        _registration = new(instance, database, contracts, lease, finality);
        _delivery = new(instance, database, contracts, lease);
        _sender = new(instance, database, contracts, lease, secrets, endpoints, null);
        _tests = new(instance, database, contracts, lease);
        _activity = new(resources, Signal); _queue = new(instance, database, contracts);
    }

    public void BindSchedules(PersistentScheduleService schedules)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(schedules);
        schedules.BindNotificationPorts(this);
    }

    NotificationSubmissionPort IWorkNotificationPorts.CreateScheduled(ExtensionManifest manifest, ExtensionScope scope,
        Func<CoreSubmission, WorkNotificationOrigin> bind)
    {
        var backend = new ScheduledNotificationSubmission(_instance, _database, _contracts, _lease, bind, this);
        return new(manifest, scope, backend, backend, _contracts);
    }

    NotificationSubmissionPort IWorkNotificationPorts.CreateManual(ExtensionManifest manifest, ExtensionScope scope,
        Func<CoreSubmission, WorkNotificationOrigin> bind)
    {
        var backend = new ManualNotificationSubmission(_instance, _database, _contracts, _lease, bind, this);
        return new(manifest, scope, backend, backend, _contracts);
    }

    internal WorkRegistration PrepareWork(AcceptedExecutionRun actualOrigin)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        var registration = _activity.BeginRegistration();
        try
        {
            _activity.Ensure(actualOrigin);
            return new WorkRegistration(this, actualOrigin, registration);
        }
        catch { registration.Dispose(); throw; }
    }
    internal sealed class WorkRegistration(NotificationRuntime owner, AcceptedExecutionRun origin, IDisposable registration) : IDisposable
    {
        private BlobReference? _source;
        private int _disposed;
        internal void CommittedScheduled(BlobReference source)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref owner._disposed) != 0, owner);
            owner._lease.VerifyHeld(owner._instance);
            if (!origin.IsActive || _source is not null && _source != source)
                throw new IOException("notification_scheduled_source_unbound");
            NotificationScheduledSource.VerifyCommitted(owner._instance, owner._database, owner._contracts, source, origin.RunId);
            _source = source;
        }
        internal void CommittedManual(BlobReference source)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            ObjectDisposedException.ThrowIf(Volatile.Read(ref owner._disposed) != 0, owner);
            owner._lease.VerifyHeld(owner._instance);
            if (!origin.IsActive || _source is not null && _source != source) throw NotificationManualCodec.Invalid();
            NotificationManualSource.VerifyCommitted(owner._instance, owner._database, owner._contracts, source, origin.RunId); _source = source;
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) registration.Dispose();
        }
    }

    public void InitializeStartup(NotificationStartupState? verified)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        using var registering = _activity.BeginRegistration();
        try
        {
            verified?.Consume(_instance, _lease.StartupGeneration);
            _registrationPending = _registration.HasPending();
            if (!_registrationPending && !_queue.HasIndexedPending()) return;
            using var root = _resources.TryAcquire(Guid.NewGuid(), [new("notifications:queue", ResourceClaimMode.Mutation)]).Lease ??
                throw new IOException("notification_startup_queue_blocked");
            _activity.Ensure(root);
        }
        catch { BlockIntegrity(); throw; }
    }

    public void OnCommitted(AttemptReceipt receipt)
    {
        using var registering = _activity.BeginRegistration();
        using var reads = new NotificationAttemptReads(_instance, _database, _contracts, _lease);
        reads.HoldJournal(receipt.JournalId);
        _records.OnCommitted(receipt);
        if (AutomaticAllowed?.Invoke() == false) DeferRegistration();
        else
        {
            try { _registration.OnCommitted(receipt); }
            catch (NotificationConfigurationUnavailable) { DeferRegistration(); }
        }
        var status = _delivery.ReadPendingForRun(receipt.Facts.RunId);
        if (status.IsRegistered && !status.IsSettled)
            _activity.Ensure(_lease.RunBudgets.AcceptedForTerminal(_database, receipt));

        void DeferRegistration()
        {
            Volatile.Write(ref _registrationPending, true);
            _activity.Ensure(_lease.RunBudgets.AcceptedForTerminal(_database, receipt));
        }
    }

    internal TaskTestAcceptance EnqueueSavedTest(ResourceOperationLease root, Guid operation,
        string subject, long catalogRevision, Guid task, long taskRevision)
    {
        using var registering = _activity.BeginRegistration();
        var queue = _activity.Ensure(root);
        return _tests.EnqueueOwned(root, _resources, queue, operation, subject, catalogRevision, task, taskRevision);
    }

    public NotificationTestResult? ReadTaskTestResult(Guid operationId, string subject) => _tests.ReadResult(operationId, subject);

    public NotificationTestAcceptance EnqueueTaskTest(Guid operation, string subject,
        long expectedCatalogRevision, Guid taskId, long expectedTaskRevision)
    {
        _lease.RequireReal();
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _lease.VerifyHeld(_instance);
        var identity = TaskTestCodec.Identity(operation, subject,
            expectedCatalogRevision, taskId, expectedTaskRevision);
        var prior = _lease.PublishExecution(() => _tests.ReadExisting(identity));
        if (prior is not null) return new(operation, taskId, false);
        var admission = _resources.TryAcquire(operation, TaskTestService.AdmissionClaims);
        using var root = admission.Lease ?? throw new InvalidOperationException(admission.Denial == ResourceLeaseDenial.Conflict
            ? "notification_resource_conflict" : "notification_host_unavailable");
        var accepted = EnqueueSavedTest(root, operation, subject, expectedCatalogRevision, taskId, expectedTaskRevision);
        return new(operation, taskId, accepted.IsNew);
    }

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("notification_runtime_already_started");
        _worker = RunAsync();
    }

    internal async Task RunPassAsync(CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (Interlocked.CompareExchange(ref _stepping, 1, 0) != 0) throw new IOException("notification_worker_already_active");
        try
        {
            _resourceReleased = null;
            _madeProgress = false;
            if (!_activity.IsActive) return;
            using var reads = new NotificationAttemptReads(_instance, _database, _contracts, _lease);
            if (Volatile.Read(ref _registrationPending) && AutomaticAllowed?.Invoke() != false)
            {
                using var registering = _activity.BeginRegistration();
                Volatile.Write(ref _registrationPending, _registration.ReconcilePending(64, cancellation) == 64);
            }
            _madeProgress |= _sender.ReconcilePendingResults(reads) != 0;
            using (var materialization = Continue(Guid.NewGuid()))
            {
                if (materialization is null) return;
                _madeProgress |= _delivery.MaterializePending(64, reads) != 0;
            }
            var sending = _queue.Read("sending", _sendingAfter, reads);
            foreach (var item in sending)
            {
                using var root = Continue(item.Operation);
                if (root is null) return;
                reads.HoldDelivery(item.Operation);
                _madeProgress |= _sender.ReconcileStoppedOwner(root, _resources, item.Reference, reads);
            }
            _sendingAfter = sending.Count == 4 ? sending[^1].Operation : null;
            foreach (var item in _queue.Read("queued", reads: reads, after: default))
            {
                cancellation.ThrowIfCancellationRequested();
                if (AutomaticAllowed?.Invoke() == false) break;
                using var root = Continue(item.Operation);
                if (root is null) return;
                reads.HoldDelivery(item.Operation);
                await _sender.SendOwnedAsync(root, _resources, item.Reference, cancellation, reads).ConfigureAwait(false);
                _madeProgress = true;
            }
            TryReleaseSettled();
        }
        finally { Volatile.Write(ref _stepping, 0); }

        ResourceOperationLease? Continue(Guid operation)
        {
            var released = _resources.ObserveRelease();
            var root = _activity.Continue(operation);
            if (root is null) _resourceReleased = released;
            return root;
        }
    }

    internal bool TryReleaseSettled()
    {
        if (Volatile.Read(ref _registrationPending)) return false;
        var epoch = _activity.ReadReleaseEpoch();
        if (epoch is null) return false;
        using var root = _activity.Continue(Guid.NewGuid());
        if (root is null || !_queue.VerifySettled()) return false;
        return _activity.TryRelease(epoch.Value);
    }

    private async Task RunAsync()
    {
        await Task.Yield();
        _recovery.Changed += Signal;
        _database.AdmissionChanged += Signal;
        try
        {
            while (!_stopping.IsCancellationRequested)
            {
                var changed = _wake.Observe();
                DateTimeOffset? due = null;
                var configurationUnavailable = false;
                try
                {
                    await RunPassAsync(_stopping.Token).ConfigureAwait(false);
                    FailureCode = _sender.FailureCode;
                }
                catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { return; }
                catch (NotificationConfigurationUnavailable) { configurationUnavailable = true; }
                catch (SqliteException)
                {
                    FailureCode = "notification_result_publication_pending";
                    due = DateTimeOffset.UtcNow.AddSeconds(1);
                }
                catch (Exception error) when (error is not (OutOfMemoryException or StackOverflowException))
                { BlockIntegrity(); return; }
                if (!configurationUnavailable && _activity.IsActive && _resourceReleased is null && due is null &&
                    AutomaticAllowed?.Invoke() != false)
                {
                    if (_madeProgress || _registrationPending) { await Task.Yield(); continue; }
                    try { due = _queue.NextAttemptAt(); }
                    catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
                    { due = DateTimeOffset.UtcNow.AddSeconds(1); }
                }
                await ChangeSignal.WaitForAnyAsync(_resourceReleased is null ? [changed] : [changed, _resourceReleased],
                    due, TimeProvider.System, _stopping.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        finally
        {
            _database.AdmissionChanged -= Signal;
            _recovery.Changed -= Signal;
        }
    }

    private void Signal()
    {
        if (Volatile.Read(ref _disposed) == 0) _wake.Pulse();
    }

    private void BlockIntegrity()
    {
        FailureCode = "notification_runtime_integrity_unverified";
        _recovery.BlockUnknown(FailureCode);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stopping.Cancel();
        try { await _worker.ConfigureAwait(false); }
        finally
        {
            try { await _sender.DisposeAsync().ConfigureAwait(false); }
            finally
            {
                _activity.Dispose(); _stopping.Dispose();
            }
        }
    }
}

internal sealed class NotificationRuntimeQueue(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
{
    internal DateTimeOffset? NextAttemptAt()
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = NotificationDeliveryRows.Command(connection, null,
            "SELECT next_attempt_at_utc_ticks FROM main.notification_deliveries WHERE state='Pending' ORDER BY next_attempt_at_utc_ticks,operation_id LIMIT 1;");
        return command.ExecuteScalar() is long ticks ? new(ticks, TimeSpan.Zero) : null;
    }

    internal bool HasIndexedPending()
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        return HasIndexedPending(connection, null);
    }

    private static bool HasIndexedPending(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT EXISTS(SELECT 1 FROM main.notification_deliveries WHERE state IN ('Pending','Sending','Unknown')) OR " +
            "EXISTS(SELECT 1 FROM main.notification_receipt_progress INDEXED BY ix_notification_receipt_pending WHERE next_ordinal<route_count);");
        return (long)command.ExecuteScalar()! != 0;
    }

    internal bool VerifySettled()
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        var version = NotificationProjectionVersion.Read(connection, null);
        using var transaction = DatabaseConnections.BeginRead(connection);
        if (HasIndexedPending(connection, transaction)) return false;
        if (version != NotificationProjectionVersion.Read(connection, transaction) || !version.IsVerified(connection))
        {
            NotificationReferenceInventory.RequireNoOrphans(connection, transaction);
            using var command = DatabaseConnections.Command(connection, transaction, ProjectionQuery);
            if ((long)command.ExecuteScalar()! != 0) throw NotificationReceiptCodec.Invalid();
        }
        transaction.Commit();
        version.RecordIfCurrent(connection);
        return true;
    }

    private const string ProjectionQuery = """
        SELECT EXISTS(SELECT 1 FROM main.notification_deliveries d
            LEFT JOIN main.operation_deduplication o ON o.operation_id=d.operation_id
            WHERE d.receipt_json IS NULL OR o.receipt_json IS NULL OR d.receipt_json<>o.receipt_json OR d.sha256<>o.request_digest
            OR d.receipt_json IS NOT coalesce(d.terminal_json,d.sending_json,d.queued_json)
            OR d.state IS NOT CASE json_extract(d.receipt_json,'$.state')
                WHEN 'queued' THEN 'Pending' WHEN 'sending' THEN 'Sending' WHEN 'succeeded' THEN 'Sent'
                WHEN 'failed' THEN 'Failed' WHEN 'unknown' THEN 'Unknown' WHEN 'skipped' THEN 'Skipped' END)
        OR EXISTS(SELECT 1 FROM main.notification_receipt_progress p
            WHERE p.next_ordinal<0 OR p.next_ordinal>p.route_count
               OR p.next_ordinal<>(SELECT count(*) FROM main.notification_receipt_routes r WHERE r.operation_id=p.operation_id)
               OR (p.next_ordinal>0 AND (
                   (SELECT min(ordinal) FROM main.notification_receipt_routes r WHERE r.operation_id=p.operation_id)<>0 OR
                   (SELECT max(ordinal) FROM main.notification_receipt_routes r WHERE r.operation_id=p.operation_id)<>p.next_ordinal-1)));
        """;

    internal IReadOnlyList<(Guid Operation, BlobReference Reference)> Read(string state, Guid? after,
        NotificationAttemptReads? reads)
    {
        if (state is not ("queued" or "sending")) throw new ArgumentException("notification_pending_state_invalid");
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var result = new List<(Guid Operation, BlobReference Reference)>();
        using (var command = NotificationDeliveryRows.Command(connection, transaction,
            "SELECT d.operation_id,d.relative_path,d.size_bytes,d.sha256 FROM main.notification_deliveries d " +
            (state == "queued" ? "WHERE d.state='Pending' AND d.next_attempt_at_utc_ticks<=$0 ORDER BY d.next_attempt_at_utc_ticks,d.operation_id LIMIT 4;" :
                "WHERE d.state='Sending' AND d.operation_id>$0 ORDER BY d.operation_id LIMIT 4;"),
            state == "queued" ? (object)DateTimeOffset.UtcNow.UtcTicks : after?.ToString("D") ?? ""))
        using (var rows = command.ExecuteReader())
            while (rows.Read()) result.Add((Guid.ParseExact(rows.GetString(0), "D"), new(rows.GetString(1), rows.GetInt64(2), rows.GetString(3))));
        foreach (var item in result)
        {
            reads?.HoldDelivery(item.Operation);
            var saved = new NotificationDeliveryEvidence(instance, database, contracts).ReadFromSnapshot(item.Reference, connection, transaction, out var transition, null);
            if (saved.Document.OperationId != item.Operation || transition.State.ToString().ToLowerInvariant() != state)
                throw new IOException("notification_pending_source_unbound");
        }
        transaction.Commit(); return result;
    }
}

public sealed class NotificationStartupState
{
    private readonly RuntimeInstance _instance;
    private readonly Guid _generation;
    private int _consumed;

    internal NotificationStartupState(RuntimeInstance instance, Guid generation)
    { _instance = instance; _generation = generation; }

    internal void Consume(RuntimeInstance instance, Guid generation)
    {
        if (_instance != instance || _generation != generation || Interlocked.Exchange(ref _consumed, 1) != 0)
            throw new IOException("notification_startup_inventory_unbound");
    }
}
