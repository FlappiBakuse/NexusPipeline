using NexusPipeline.Platform.Composition;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Runtime.Versioning;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
internal sealed class ExecutionAdmissionPort : IExecutionAdmissionPort
{
    private readonly object _owner = new();
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly ContractReader _contracts;
    private readonly InstanceLease _lease;
    private readonly ResourceLeaseManager _resources;
    private readonly RecoveryIndex _index;
    private readonly ExecutionQueueService _inbox;
    private readonly ExecutionPlanBuilder _builder;
    private readonly RunAttemptAcceptance _acceptance;
    private readonly RecoveryCoordinator _publication;
    private readonly PayloadApplyRoots _roots;
    private readonly IReadOnlyDictionary<Guid, PreparedMuMuDiscovery>? _discoveries;
    private readonly PreparedExecutionOrigin? _scheduledOrigin;
    private readonly PreparedExecutionRetry? _retryOrigin;

    internal ExecutionAdmissionPort(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, InstanceLease lease,
        ResourceLeaseManager resources, RecoveryIndex index, ExecutionQueueService inbox, ExecutionPlanBuilder builder,
        IAttemptPersistenceObserver? observer, PayloadApplyRoots roots)
    {
        _instance = instance; _database = database; _contracts = contracts; _lease = lease; _resources = resources;
        _index = index; _inbox = inbox; _builder = builder; _acceptance = new(instance, contracts, database, observer);
        _publication = new(new OperationRecoveryStore(database), new AdmissionPublicationEvidence(instance, database, contracts), index, null);
        _roots = roots;
    }

    private ExecutionAdmissionPort(ExecutionAdmissionPort source, IReadOnlyDictionary<Guid, PreparedMuMuDiscovery>? discoveries,
        PreparedExecutionOrigin? scheduledOrigin, PreparedExecutionRetry? retryOrigin)
    {
        _instance = source._instance; _database = source._database; _contracts = source._contracts; _lease = source._lease;
        _resources = source._resources; _index = source._index; _inbox = source._inbox; _builder = source._builder;
        _acceptance = source._acceptance; _publication = source._publication;
        _roots = source._roots;
        _scheduledOrigin = scheduledOrigin ?? source._scheduledOrigin;
        _retryOrigin = retryOrigin ?? source._retryOrigin;
        _discoveries = discoveries?.ToDictionary(item => item.Key, item => item.Value);
        if (_discoveries is not null && _discoveries.Any(item => item.Key == Guid.Empty || item.Value is null))
            throw new ArgumentException("execution_mumu_discovery_input_invalid");
    }

    internal ExecutionAdmissionPort WithTargetDiscoveries(IReadOnlyDictionary<Guid, PreparedMuMuDiscovery> discoveries)
    {
        ArgumentNullException.ThrowIfNull(discoveries);
        return new(this, discoveries, null, null);
    }

    internal ExecutionAdmissionPort WithScheduledOrigin(PreparedExecutionOrigin origin) => new(this, _discoveries, origin, null);

    internal ExecutionAdmissionPort WithRetry(PreparedExecutionRetry retry) => new(this, _discoveries, retryOrigin: retry, scheduledOrigin: null);

    public OperationIdentity Identity(Guid operationId, string subject, ExecutionSelectionRequest request)
    {
        _lease.VerifyHeld(_instance);
        _retryOrigin?.RequireRequest(operationId, subject, request, false);
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        ExecutionRetryRows.RequireExplicit(connection, transaction, operationId, _retryOrigin?.Intent);
        transaction.Commit();
        var identity = ExecutionStartIdentity.Create(operationId, subject, request);
        if (_retryOrigin is null && _acceptance.LookupStart(identity) is null)
            new ConfigurationImportService(_instance, _database, _contracts, _lease, _resources, null)
                .EstablishMissing(subject, request, DateTimeOffset.UtcNow);
        return identity;
    }
    public IExecutionAdmissionReceipt? Lookup(OperationIdentity identity)
    {
        _lease.VerifyHeld(_instance);
        var receipt = _acceptance.LookupStart(identity);
        if (receipt is not null) { _scheduledOrigin?.RequireReceipt(receipt, _contracts); _retryOrigin?.RequireReceipt(receipt); }
        return receipt;
    }

    public IExecutionAdmissionDraft Prepare(ExecutionSelectionRequest request, DateTimeOffset createdAt)
    {
        var started = TimeProvider.System.GetTimestamp();
        var firstPreparedAt = _retryOrigin?.FirstPreparedAtUtc ?? (_scheduledOrigin is null ? TimeProvider.System.GetUtcNow() :
            _lease.RunBudgets.PreparedAt(_scheduledOrigin.RunId) ?? TimeProvider.System.GetUtcNow());
        if (_scheduledOrigin is not null || _retryOrigin is not null) createdAt = firstPreparedAt;
        var draft = _retryOrigin is not null ? _builder.PrepareRetry(_retryOrigin) : _scheduledOrigin is not null ? _builder.PrepareScheduled(request, createdAt, _scheduledOrigin, _discoveries) :
            _discoveries is null ? _builder.PrepareForAdmission(request, createdAt) :
            _builder.PrepareWithDiscoveries(request, createdAt, _discoveries);
        try
        {
            var shared = _retryOrigin?.TimeBudget;
            if (_scheduledOrigin is { } origin)
            {
                using var metadata = origin.AcquireMetadata(_resources);
                shared = _lease.PublishExecution(() => _lease.RunBudgets.PrepareScheduled(origin.RunId, draft,
                    TimeProvider.System, started, firstPreparedAt, origin.MarkExecutionPrepared));
            }
            return new ExecutionAdmissionDraft(_owner, draft, TimeProvider.System, started, firstPreparedAt, shared, AutomaticSource());
        }
        catch { draft.Dispose(); throw; }
    }

    private bool AutomaticSource()
    {
        if (_scheduledOrigin is not null) return true;
        if (_retryOrigin is null) return false;
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.schedule_state WHERE run_id=$run UNION ALL SELECT 1 FROM main.startup_queue WHERE run_id=$run);";
        command.Parameters.AddWithValue("$run", _retryOrigin.Intent.Frozen.RunId.ToString("D"));
        return (long)command.ExecuteScalar()! == 1;
    }

    public IPreparedExecutionAdmission Freeze(OperationIdentity identity, IExecutionAdmissionDraft draft, ResourceOperationLease root)
        => new ExecutionAdmissionPreparation(_owner, _instance, _database, _contracts, _lease, _resources, _index, _builder, _roots).Freeze(identity, Require(draft), root, _retryOrigin);

    public IExecutionAdmissionReceipt CommitAndHandoff(OperationIdentity identity, IExecutionAdmissionDraft draft,
        IPreparedExecutionAdmission prepared, ResourceOperationLease root, DateTimeOffset acceptedAt)
        => _inbox.Commits.Run(() => Commit(identity, Require(draft), Require(prepared, identity), root, acceptedAt));

    private IExecutionAdmissionReceipt Commit(OperationIdentity identity, ExecutionAdmissionDraft draft,
        PreparedExecutionAdmission prepared, ResourceOperationLease root, DateTimeOffset acceptedAt)
    {
        _lease.VerifyHeld(_instance);
        var replay = _acceptance.LookupStart(identity);
        if (replay is not null) { _scheduledOrigin?.RequireReceipt(replay, _contracts); _retryOrigin?.RequireReceipt(replay); return replay; }
        if (!_index.Current.IsReady) throw new ExecutionSelectionException("execution_host_unavailable");
        using var inboxReservation = _inbox.Reserve(identity.OperationId);
        try
        {
            using var borrow = root.Borrow(_resources, identity.OperationId, ExecutionPlanResources.Claims(prepared.Total.Plan.ReadWire()));
            var accepted = borrow.Use(() => _lease.PublishExecution(() =>
            {
                if (!_index.Current.IsReady) throw new ExecutionSelectionException("execution_host_unavailable");
                var result = _acceptance.AcceptStart(identity, draft.Draft, prepared.Attempt, acceptedAt, _scheduledOrigin, _retryOrigin);
                if (result.Acceptance.IsNew) _lease.RunBudgets.Accept(prepared, root, _resources);
                VerifyPublication();
                return result;
            }));
            if (accepted.Acceptance.IsNew) _inbox.Publish(identity, prepared, root, accepted);
            return accepted;
        }
        catch (Exception failure)
        {
            try { ReconcileFailure(identity); }
            catch (Exception reconciliation) { throw new AggregateException("execution_acceptance_reconciliation_required", failure, reconciliation); }
            throw;
        }
    }

    private void PublishVerified() => _lease.PublishExecution(VerifyPublication);

    private void VerifyPublication()
    {
        _lease.VerifyHeld(_instance);
        _publication.VerifyAndPublish();
        ConfigurationRecoveryHolds.Publish(_database, _index, _roots);
    }

    private void ReconcileFailure(OperationIdentity identity)
    {
        _index.BlockUnknown("execution_acceptance_reconciliation_required");
        _lease.VerifyHeld(_instance);
        var accepted = _acceptance.LookupStart(identity);
        if (accepted is not null)
        {
            var journal = new OperationRecoveryStore(_database).ReadJournal(accepted.JournalId);
            using var work = new PreparedRecoveryHandler(_instance, _contracts, _database, id =>
            {
                var stopped = new OperationWriterStore(_database).ObserveForCurrentExecutor(id, null);
                return new(_instance.InstanceId, id, stopped.IsComplete, stopped.State);
            }, null, null).Prepare(journal);
            _ = work.Execute();
        }
        PublishVerified();
    }

    private ExecutionAdmissionDraft Require(IExecutionAdmissionDraft draft) => draft is ExecutionAdmissionDraft value && ReferenceEquals(value.Owner, _owner)
        ? value : throw new IOException("execution_admission_draft_unbound");

    private PreparedExecutionAdmission Require(IPreparedExecutionAdmission prepared, OperationIdentity identity)
    {
        if (prepared is not PreparedExecutionAdmission value || !ReferenceEquals(value.Owner, _owner) || value.Identity != identity)
            throw new IOException("execution_admission_preparation_unbound");
        value.RequireLive(); return value;
    }
}

internal sealed class ExecutionAdmissionDraft : IExecutionAdmissionDraft
{
    internal object Owner { get; }
    internal ExecutionPlanDraft Draft { get; }
    public IReadOnlyList<ResourceClaim> Claims { get; }
    internal ExecutionTimeBudget TimeBudget { get; }
    internal DateTimeOffset FirstPreparedAtUtc { get; }
    internal bool Automatic { get; }

    internal ExecutionAdmissionDraft(object owner, ExecutionPlanDraft draft, TimeProvider clock, long startedTimestamp,
        DateTimeOffset? firstPreparedAtUtc, ExecutionTimeBudget? sharedBudget, bool automatic)
    {
        Owner = owner; Draft = draft; FirstPreparedAtUtc = firstPreparedAtUtc ?? clock.GetUtcNow();
        Automatic = automatic;
        var plan = draft.ReadPlan() ?? throw new ExecutionSelectionException(draft.Explanation.ReasonCode);
        var wire = plan.ReadWire();
        Claims = ExecutionPlanResources.Claims(wire);
        TimeBudget = sharedBudget ?? new(clock, startedTimestamp, TimeSpan.FromSeconds(wire.Budget.TotalTimeoutSeconds),
            DateTimeOffset.Parse(wire.RetryPolicy.DeadlineUtc, System.Globalization.CultureInfo.InvariantCulture), default);
    }

    public void Dispose() => Draft.Dispose();
}

internal sealed class PreparedExecutionAdmission : IPreparedExecutionAdmission
{
    private readonly object _gate = new();
    private List<IDisposable>? _held;
    private bool _logsReleased;
    internal object Owner { get; }
    internal OperationIdentity Identity { get; }
    internal PreparedExecutionPlan Total { get; }
    internal PreparedAttemptPlan Attempt { get; }
    internal IReadOnlyDictionary<string, PreparedConfigurationRun> Configurations { get; }
    internal IReadOnlyList<IDisposable> LogGuards { get; }
    internal ExecutionTimeBudget TimeBudget { get; }
    internal DateTimeOffset FirstPreparedAtUtc { get; }
    internal PreparedExecutionNetwork? Network { get; }
    internal IReadOnlyDictionary<string, ExecutionProviderRegistry.PreparedExecutionProvider> Providers { get; }
    internal ExecutionRunDisplay? Display { get; init; }
    internal PayloadApplyRoots PayloadRoots { get; }
    internal NexusPipeline.Platform.Emulation.EmulatorTargetService? Emulators { get; init; }

    internal PreparedExecutionAdmission(object owner, OperationIdentity identity, PreparedExecutionPlan total,
        PreparedAttemptPlan attempt, IReadOnlyDictionary<string, PreparedConfigurationRun> configurations,
        IReadOnlyList<IDisposable> logGuards, List<IDisposable> held, ExecutionTimeBudget timeBudget, PreparedExecutionNetwork? network, PayloadApplyRoots payloadRoots,
        IReadOnlyDictionary<string, ExecutionProviderRegistry.PreparedExecutionProvider>? providers, DateTimeOffset? firstPreparedAtUtc)
    {
        PayloadRoots = payloadRoots; FirstPreparedAtUtc = firstPreparedAtUtc ?? default;
        Providers = providers ?? new Dictionary<string, ExecutionProviderRegistry.PreparedExecutionProvider>();
        Owner = owner; Identity = identity; Total = total; Attempt = attempt;
        Configurations = configurations; LogGuards = logGuards; _held = held; TimeBudget = timeBudget; Network = network;
    }

    internal void RequireLive() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _held) is null, this);

    internal void ReleaseLogGuards()
    {
        lock (_gate)
        {
            RequireLive();
            if (_logsReleased) return;
            if (LogGuards.Any(guard => !_held!.Contains(guard))) throw new IOException("execution_log_guard_ownership_changed");
            foreach (var guard in LogGuards) _held!.Remove(guard);
            _logsReleased = true;
        }
        for (var index = LogGuards.Count - 1; index >= 0; index--) LogGuards[index].Dispose();
    }

    public void Dispose()
    {
        List<IDisposable>? held;
        lock (_gate) held = Interlocked.Exchange(ref _held, null);
        if (held is null) return;
        for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose();
    }
}
