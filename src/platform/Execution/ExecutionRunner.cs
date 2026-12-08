using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
public sealed class ExecutionRunner
{
    private readonly ConfigurationSessionFactory _configurationFactory;
    private readonly RuntimeInstance _instance;
    private readonly ExecutionLiveMedia? _liveMedia;
    private TaskAdapterService? _adapters;
    private readonly NexusStateDatabase _database;
    private readonly ContractReader _contracts;
    private readonly InstanceLease _lease;
    private readonly ResourceLeaseManager _resources;
    private readonly RecoveryIndex _index;
    internal ExecutionQueueService Queue { get; }
    private readonly object _gate = new();
    private readonly IAttemptTerminalObserver? _terminalObserver;
    private bool _started;

    public ExecutionRunner(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, InstanceLease lease,
        ResourceLeaseManager resources, RecoveryIndex index, ExecutionQueueService queue, IAttemptTerminalObserver? terminalObserver, ExecutionLiveMedia? liveMedia, ConfigurationSessionFactory? configurationFactory)
    {
        _configurationFactory = configurationFactory ?? new(instance, database, contracts, lease, index);
        lease.VerifyHeld(instance); queue.Bind(instance, resources, index);
        if (!resources.UsesRecoveryIndex(index)) throw new IOException("execution_runtime_recovery_index_unbound");
        _liveMedia = liveMedia; _instance = instance; _database = database; _contracts = contracts; _lease = lease; _resources = resources; _index = index; Queue = queue; _terminalObserver = terminalObserver;
    }

    public void ConfigureTaskAdapters(ITaskAdapterPort adapters)
    {
        if (adapters is not TaskAdapterService installed) throw new IOException("adapter_service_owner_unbound");
        installed.RequireOwner(_instance, _database, _lease, _resources);
        lock (_gate)
        {
            if (_started || _adapters is not null) throw new IOException("adapter_service_configuration_closed");
            _adapters = installed;
        }
    }

    public async Task<AttemptReceipt?> RunNextAsync(CancellationToken hostStopping)
    {
        Enter();
        try
        {
            var accepted = Queue.TakeNext();
            return accepted is null ? null : await ExecuteAsync(accepted, hostStopping).ConfigureAwait(false);
        }
        finally { Queue.EndConsumption(); }
    }

    public async Task RunAsync(CancellationToken hostStopping)
    {
        Enter();
        using var dispatch = CancellationTokenSource.CreateLinkedTokenSource(hostStopping);
        try
        {
            // Resource admission owns conflicts. The queue capacity bounds concurrent runners.
            var consumers = Enumerable.Range(0, Queue.Capacity).Select(_ => ConsumeAsync()).ToArray();
            await Task.WhenAll(consumers).ConfigureAwait(false);
        }
        finally { Queue.EndConsumption(); }

        async Task ConsumeAsync()
        {
            while (!Queue.RequiresGlobalReconciliation)
            {
                AcceptedExecutionAdmission? accepted;
                if (hostStopping.IsCancellationRequested)
                { accepted = Queue.TakeNext(); if (accepted is null) return; }
                else
                {
                    try { accepted = await Queue.WaitNextAsync(dispatch.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (dispatch.IsCancellationRequested) { continue; }
                }
                try { _ = await ExecuteAsync(accepted, hostStopping).ConfigureAwait(false); }
                catch when (Queue.FailureCode is not null)
                { if (Queue.RequiresGlobalReconciliation) { dispatch.Cancel(); return; } }
            }
        }
    }

    private async Task<AttemptReceipt> ExecuteAsync(AcceptedExecutionAdmission accepted, CancellationToken hostStopping)
    {
        AttemptRuntimeSession? session = null;
        var terminalObserved = false;
        var progress = Queue.Track(accepted);
        try
        {
            session = new(_instance, _database, _contracts, _lease, _resources, _index, accepted, liveMedia: _liveMedia, adapters: _adapters, progress: progress, configurationFactory: _configurationFactory, targetObserver: null, hookResultFlushed: null);
            var receipt = await new ExecutionAttemptCoordinator().RunAsync(session, hostStopping).ConfigureAwait(false);
            ObserveTerminal(receipt);
            return receipt;
        }
        catch (Exception error)
        {
            ExecutionFailureTrace.Record(accepted, error);
            if (!terminalObserved && session?.CommittedReceipt is { } recovered)
            {
                ObserveTerminal(recovered);
                if (recovered.Facts.Lifecycle == LifecycleOutcome.Cancelled) return recovered;
            }
            Queue.Fail(session, progress);
            throw;
        }
        finally
        {
            if (session?.IsTerminal == true)
            {
                Queue.Complete(accepted.Identity.OperationId);
                session.Dispose();
            }
            else if (session is null) accepted.Dispose();
        }

        void ObserveTerminal(AttemptReceipt receipt)
        {
            terminalObserved = true;
            try
            {
                _terminalObserver?.OnCommitted(receipt);
                var finality = new ExecutionRunFinality(_instance, _database, _contracts);
                if (finality.IsFinal(receipt)) _lease.RunBudgets.ReleaseFinal(_database, receipt, finality);
            }
            catch
            {
                _index.BlockUnknown("execution_terminal_notification_pending");
                throw;
            }
        }
    }

    private void Enter()
    {
        _lease.VerifyHeld(_instance);
        lock (_gate)
        {
            Queue.BeginConsumption();
            _started = true;
        }
    }
}
