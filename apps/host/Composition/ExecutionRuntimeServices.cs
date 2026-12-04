using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Host.Lifecycle;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Networking;
using NexusPipeline.Platform.Execution.Judgement;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Execution;
using NexusPipeline.Platform.Storage.Scheduling;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage.Notifications;
using NexusPipeline.Platform.Storage.Records;
using NexusPipeline.Platform.Storage.Secrets;
using NexusPipeline.Platform.Storage.Configuration;

namespace NexusPipeline.Host.Composition;

internal sealed class ExecutionRuntimeServices : IAsyncDisposable
{
    private readonly CancellationTokenSource _retryStopping = new();
    private CancellationTokenRegistration _shutdown;
    private Task _consumerTask = Task.CompletedTask;
    private Task _retryTask = Task.CompletedTask;
    private Task _retentionTask = Task.CompletedTask;
    private Task _configurationCleanupTask = Task.CompletedTask;
    private readonly ConfigurationWorkspaceCleanup _configurationCleanup;
    private readonly NexusStateDatabase _state;
    private int _stopped;
    internal ExecutionAdmissionService Admission { get; }
    internal ExecutionRuntimeConsumer Consumer { get; }
    internal ExecutionLiveMedia LiveMedia { get; }
    internal PersistentScheduleService Scheduling { get; }
    internal ExecutionRetryService Retry { get; }
    internal CompletionActionService Completion { get; }
    internal LocalCompletionAuthorization Authorization { get; }
    internal NotificationRuntime Notifications { get; }
    internal RecordHistoryRetention Retention { get; }
    internal HostCompletionExit Exit { get; } = new();

    internal ExecutionRuntimeServices(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, InstanceLease lease,
        ResourceLeaseManager resources, HostLifecycle lifecycle, RecoveryIndex recovery, ExecutionProviderRegistry providers, SecretFieldService secrets,
        NativeClientBinding? nativeBinding = null, NotificationStartupState? notifications = null,
        Func<bool>? automationAllowed = null, Func<bool>? notificationsAllowed = null)
    {
        using var paths = DirectoryAttributeScope.Hold(instance);
        var inbox = new ExecutionAdmissionInbox();
        _state = lease.OpenState();
        Retention = new(database, new(instance, database, contracts, lease, resources, recovery));
        _configurationCleanup = new(instance, database, contracts, lease, resources);
        Admission = new(instance, database, contracts, lease, resources, recovery, inbox, new(5, 5, 30),
            judgementRuntime: new(PhysicalPathPolicy.RuntimeProcessPath(),
                JudgementRuntimeDiscovery.FindPython()) { SingleFileCaptureHost = ExecutionCaptureInputs.IsSingleFileHost() }, providers: providers);
        Notifications = new(instance, database, contracts, lease, resources, recovery, secrets) { AutomaticAllowed = notificationsAllowed };
        try { Notifications.InitializeStartup(notifications); }
        catch { Notifications.DisposeAsync().AsTask().GetAwaiter().GetResult(); throw; }
        var finality = new ExecutionRunFinality(instance, database, contracts);
        try { Authorization = new(instance, database, contracts, lease, finality, nativeBinding); }
        catch { Notifications.DisposeAsync().AsTask().GetAwaiter().GetResult(); throw; }
        try { Completion = new(instance, database, contracts, lease, lifecycle, resources, recovery, finality, Authorization, Exit); }
        catch
        {
            Authorization.DisposeAsync().AsTask().GetAwaiter().GetResult();
            Notifications.DisposeAsync().AsTask().GetAwaiter().GetResult(); throw;
        }
        var terminal = new TerminalObserver(Notifications, Completion, () => Retention.OnRunEnded());
        LiveMedia = new(instance.InstanceId);
        Consumer = new(instance, database, contracts, lease, resources, recovery, inbox, terminal, LiveMedia, new(instance, database, contracts, lease, recovery));
        Retry = new(instance, database, contracts, lease, Admission, terminal, automationAllowed, recovery);
        try
        {
            Scheduling = new(instance, database, lease, resources, lifecycle, recovery, Admission, contracts: contracts,
                automaticAllowed: automationAllowed);
            Notifications.BindSchedules(Scheduling);
        }
        catch
        {
            try { Completion.StopAsync().GetAwaiter().GetResult(); }
            finally
            {
                try { Notifications.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
                finally { Authorization.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
            }
            throw;
        }
    }

    internal void Start(IHostApplicationLifetime lifetime)
    {
        Exit.Bind(lifetime);
        _shutdown = lifetime.ApplicationStopping.Register(_retryStopping.Cancel);
        Notifications.Start();
        _ = Completion.RunAsync();
        _consumerTask = Consumer.RunAsync(lifetime.ApplicationStopping);
        Scheduling.Start();
        _retryTask = Retry.RunAsync(_retryStopping.Token);
        _configurationCleanupTask = _configurationCleanup.RunAsync(_retryStopping.Token);
        _retentionTask = Task.Run(() => RunHistoryMaintenanceAsync(_retryStopping.Token));
    }

    internal async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0) return;
        try { await Scheduling.StopAsync().ConfigureAwait(false); }
        finally
        {
            _shutdown.Dispose(); _retryStopping.Cancel();
            try { await Task.WhenAll(_retryTask, _retentionTask, _configurationCleanupTask).ConfigureAwait(false); }
            finally
            {
                try { await _consumerTask.ConfigureAwait(false); }
                finally
                {
                    try { await Completion.StopAsync().ConfigureAwait(false); }
                    finally
                    {
                        try { await Notifications.DisposeAsync().ConfigureAwait(false); }
                        finally { await Authorization.DisposeAsync().ConfigureAwait(false); _retryStopping.Dispose(); }
                    }
                }
            }
        }
    }
    public ValueTask DisposeAsync() => new(StopAsync());

    private async Task RunHistoryMaintenanceAsync(CancellationToken stopping)
    {
        try
        {
            await _state.RebuildHistoryAsync(stopping).ConfigureAwait(false);
            await Retention.RunAsync(stopping).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
    }

    private sealed class TerminalObserver(NotificationRuntime notifications, CompletionActionService completion, Action runEnded)
        : IAttemptTerminalObserver
    {
        public void OnCommitted(AttemptReceipt receipt)
        { notifications.OnCommitted(receipt); completion.OnCommitted(receipt); runEnded(); }
    }
}
