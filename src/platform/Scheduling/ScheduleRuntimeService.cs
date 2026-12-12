using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Scheduling;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Scheduling;

internal sealed class ScheduleResourceUnavailable(ResourceLeaseAdmission admission) : IOException("schedule_admission_blocked")
{
    internal Task? Released { get; } = admission.ConflictReleased;
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal sealed class ScheduleRuntimeService(IScheduleOccurrenceStore store, IScheduledExecutionAdmission admission, TimeProvider clock,
    StartupQueueDispatch? startup, NexusPipeline.Core.Maintenance.HostLifecycle? lifecycle,
    ScheduledProviderDispatch? providers, RunDaysMaintenance? runDays, Func<bool>? automaticAllowed,
    NexusStateDatabase? database,
    NexusPipeline.Core.Configuration.RecoveryIndex? recovery, Settings.RuntimeConfigStore? config)
{
    private readonly ScheduleTick _ticks = new();
    private readonly CancellationTokenSource _stopping = new();
    private Task _loop = Task.CompletedTask;
    private int _started;
    private long? _highestCommittedMinute;
    private readonly ChangeSignal _inputs = new();
    private readonly List<Task> _conflicts = [];
    private DateTimeOffset? _retryAt;

    internal void Initialize()
    {
        if (automaticAllowed?.Invoke() == false) return;
        try
        {
            runDays?.Tick();
            startup?.Initialize();
            CommitMinute();
        }
        catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
        { _retryAt = clock.GetUtcNow().AddSeconds(1); }
        catch (ScheduleResourceUnavailable) { }
        catch (AutomationConfigurationUnavailable) { }
    }

    internal Task RunAsync()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0) throw new InvalidOperationException("schedule_already_started");
        return _loop = RunCoreAsync();
    }

    internal Task TickAsync() => _ticks.Run(async () =>
    {
        _conflicts.Clear();
        _retryAt = null;
        if (_stopping.IsCancellationRequested || automaticAllowed?.Invoke() == false ||
            lifecycle?.Phase == NexusPipeline.Core.Maintenance.HostLifecyclePhase.ClosePermitted) return;
        try
        {
            var canCommit = lifecycle is null || lifecycle.Phase == NexusPipeline.Core.Maintenance.HostLifecyclePhase.Running;
            if (canCommit)
            {
                runDays?.Tick();
                if (runDays?.ConflictReleased is { } released) _conflicts.Add(released);
            }
            try { startup?.Tick(_stopping.Token, canCommit, _conflicts); }
            catch (ScheduleResourceUnavailable error) { WaitForRelease(error); }
            if (canCommit)
                try { CommitMinute(); }
                catch (ScheduleResourceUnavailable error) { WaitForRelease(error); }
            if (providers is not null) await providers.TickAsync(canCommit, _conflicts).ConfigureAwait(false);
            foreach (var occurrence in store.ReadWaiting(64))
            {
                if (_stopping.IsCancellationRequested || automaticAllowed?.Invoke() == false) break;
                try { _ = await admission.StartAsync(occurrence, _stopping.Token).ConfigureAwait(false); }
                catch (ExecutionSelectionException error) when (error.Message is "execution_resource_conflict" or "execution_host_unavailable" or "execution_admission_inbox_full" or
                    "execution_catalog_revision_conflict" or "execution_settings_revision_conflict")
                { if (error.AdmissionAvailable is { } available) _conflicts.Add(available); }
                catch (ExecutionSelectionException error) when (error.Message == "execution_schedule_cancelled")
                { _ = store.BlockWaiting(occurrence, "schedule_source_cancelled"); }
                catch (ExecutionSelectionException) { _ = store.BlockWaiting(occurrence, "schedule_source_unavailable"); }
                catch (NexusPipeline.Core.Configuration.ConfigurationException)
                { _ = store.BlockWaiting(occurrence, "schedule_source_unavailable"); }
                catch (ScheduleResourceUnavailable error) { WaitForRelease(error); }
                catch (IOException error) when (error.Message == "execution_budget_continuity_unknown")
                { _ = store.BlockWaiting(occurrence, "schedule_budget_continuity_unknown"); }
            }
        }
        catch (SqliteException error) when (error.SqliteErrorCode is 5 or 6)
        { _retryAt = clock.GetUtcNow().AddSeconds(1); }

        catch (ScheduleResourceUnavailable error) { WaitForRelease(error); }

        void WaitForRelease(ScheduleResourceUnavailable error)
        { if (error.Released is { } released) _conflicts.Add(released); }
    });

    private void CommitMinute()
    {
        var now = clock.GetUtcNow();
        if (now.Offset != TimeSpan.Zero || now < DateTimeOffset.UnixEpoch) throw new IOException("schedule_clock_invalid");
        var minute = now.ToUnixTimeSeconds() / 60;
        if (_highestCommittedMinute is not null && minute <= _highestCommittedMinute) return;
        _ = store.CommitCurrentMinute();
        _highestCommittedMinute = Math.Max(minute, store.ReadCheckpoint().Watermark.HighestUtcMinute ?? minute);
    }

    internal async Task StopAsync()
    {
        _stopping.Cancel(); providers?.RequestStop();
        try { await _ticks.StopAsync().ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        if (providers is not null) await providers.StopAsync().ConfigureAwait(false);
        try { await _loop.ConfigureAwait(false); }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
    }

    private async Task RunCoreAsync()
    {
        using var clockEvents = database is null ? null : new ScheduleClockEvents();
        if (clockEvents is not null) await clockEvents.Ready.ConfigureAwait(false);
        if (recovery is not null) recovery.Changed += Wake;
        if (config is not null) config.Changed += ConfigurationChanged;
        if (database is not null && providers is not null) database.ExtensionDocumentCommitted += providers.DocumentCommitted;
        if (lifecycle is not null) lifecycle.PhaseChanged += Wake;
        long clockVersion = 0, resumeVersion = 0;
        try
        {
            while (!_stopping.IsCancellationRequested)
            {
                var changed = _inputs.Observe();
                var clockChanged = clockEvents?.Changed.Observe();
                var configured = database?.ScheduleChanged.Observe();
                var providerChanged = providers?.Changed.Observe();
                var now = clock.GetUtcNow();
                if (clockEvents is not null)
                {
                    var resume = clockEvents.ResumeVersion;
                    if (resume != resumeVersion)
                    {
                        resumeVersion = resume;
                        _highestCommittedMinute = Math.Max(_highestCommittedMinute ?? 0, now.ToUnixTimeSeconds() / 60);
                    }
                    var version = clockEvents.ClockVersion;
                    if (version != clockVersion) { clockVersion = version; providers?.InvalidatePlans(); }
                }
                DateTimeOffset? due = null;
                try
                {
                    if (clockEvents?.IsSuspended != true && automaticAllowed?.Invoke() != false)
                    {
                        await TickAsync().ConfigureAwait(false);
                        var canCommit = lifecycle is null || lifecycle.Phase == HostLifecyclePhase.Running;
                        due = NextDeadline(now, canCommit);
                    }
                    else _conflicts.Clear();
                }
                catch (AutomationConfigurationUnavailable) { _conflicts.Clear(); }
                var wakeups = new[] { changed, clockChanged, configured, providerChanged };
                await ChangeSignal.WaitForAnyAsync(wakeups.OfType<Task>().Concat(_conflicts), due, clock, _stopping.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested) { }
        catch (InvalidOperationException error) when (_stopping.IsCancellationRequested && error.Message == "schedule_stopping") { }
        finally
        {
            if (recovery is not null) recovery.Changed -= Wake;
            if (config is not null) config.Changed -= ConfigurationChanged;
            if (database is not null && providers is not null) database.ExtensionDocumentCommitted -= providers.DocumentCommitted;
            if (lifecycle is not null) lifecycle.PhaseChanged -= Wake;
        }

        void ConfigurationChanged() { providers?.InvalidatePlans(); Wake(); }
        void Wake() => _inputs.Pulse();

        DateTimeOffset? NextDeadline(DateTimeOffset now, bool canCommit)
        {
            var schedule = canCommit ? (store as ScheduleOccurrenceStore)?.NextDue(now) : null;
            var runDay = canCommit ? runDays?.NextDue(now) : null;
            return new[] { schedule, runDay, providers?.NextDue(canCommit), _retryAt }.Min();
        }
    }
}
