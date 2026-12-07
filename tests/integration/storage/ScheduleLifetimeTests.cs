using System.Runtime.Versioning;
using System.Runtime.InteropServices;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Scheduling;
using NexusPipeline.Host.Lifecycle;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Settings;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ScheduleLifetimeTests
{
    [Fact(DisplayName = "The Scheduler Clock Window Receives Native Suspend Resume And Time Changes")]
    public async Task ReceivesWindowsClockEvents()
    {
        using var events = new ScheduleClockEvents();
        var window = await events.Ready.WaitAsync(TimeSpan.FromSeconds(5));
        await Signal(0x0218, 4);
        Assert.True(events.IsSuspended);
        await Signal(0x0218, 18);
        Assert.False(events.IsSuspended);
        Assert.Equal(1, events.ResumeVersion);
        var clock = events.ClockVersion;
        await Signal(0x001e, 0);
        Assert.Equal(clock + 1, events.ClockVersion);
        await Signal(0x001a, 0);
        Assert.Equal(clock + 2, events.ClockVersion);

        async Task Signal(uint message, uint parameter)
        {
            var changed = events.Changed.Observe();
            Assert.NotEqual(IntPtr.Zero,
                SendMessageTimeoutW(window, message, new UIntPtr(parameter), IntPtr.Zero, 2, 5000, out _));
            await changed.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, UIntPtr parameter, IntPtr payload,
        uint flags, uint milliseconds, out UIntPtr result);

    [Fact(DisplayName = "Deadline Waiting Schedules Only Pending Work And A New Signal Cancels The Old Deadline")]
    public async Task WaitsForDeadlineOrChangeWithoutIdleTimer()
    {
        var clock = new CompletionControlledClock();
        var changed = new NexusPipeline.Platform.Storage.ChangeSignal();
        var idle = NexusPipeline.Platform.Storage.ChangeSignal.WaitAsync(changed.Observe(), null, clock, default);
        Assert.Null(clock.NextDelay);
        clock.Advance(TimeSpan.FromDays(1));
        Assert.False(idle.IsCompleted);
        changed.Pulse();
        await idle.WaitAsync(TimeSpan.FromSeconds(3));
        var delay = TimeSpan.FromMilliseconds(1234);
        var waiting = NexusPipeline.Platform.Storage.ChangeSignal.WaitAsync(changed.Observe(), clock.GetUtcNow() + delay, clock, default);
        Assert.Equal(delay, clock.NextDelay);
        clock.Advance(delay - TimeSpan.FromTicks(1));
        Assert.False(waiting.IsCompleted);
        clock.Advance(TimeSpan.FromTicks(1));
        await waiting.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Null(clock.NextDelay);
    }

    [Fact(DisplayName = "Weekly Deadlines Recompute Across The Spring Gap And Autumn Fold")]
    public void ComputesLocalSlotsAcrossDaylightSaving()
    {
        var eastern = TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time");
        var spring = DateTimeOffset.Parse("2026-03-08T06:00:00Z");
        var autumn = DateTimeOffset.Parse("2026-11-01T05:30:00Z");
        Assert.Equal(DateTimeOffset.Parse("2026-03-15T06:30:00Z"),
            NexusPipeline.Core.Scheduling.ScheduleMinutePolicy.NextLocalMinute(spring, eastern, 150, [0]));
        Assert.Equal(DateTimeOffset.Parse("2026-11-01T06:30:00Z"),
            NexusPipeline.Core.Scheduling.ScheduleMinutePolicy.NextLocalMinute(autumn, eastern, 90, [0]));
    }

    [Fact(DisplayName = "The Persistent Scheduler Arms The Actual Next Minute And Runs Only When It Arrives")]
    public async Task DispatchesAtExactScheduledMinute()
    {
        var clock = new CompletionControlledClock();
        using var fixture = new ScheduleNativeFixture(clock, nextMinute: true);
        var source = fixture.Source;
        var service = new PersistentScheduleService(source.Instance, source.Database, source.Lease,
            fixture.Base.Resources, fixture.Base.Lifecycle, fixture.Base.Index, fixture.Base.Service, clock, null, null);
        using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            service.Start();
            while (clock.NextDelay is null && service.IsRunning) await Task.Delay(10, stopping.Token);
            var dueIn = fixture.TriggerUtc - clock.GetUtcNow();
            Assert.True(dueIn > TimeSpan.Zero);
            var armed = clock.NextDelay!.Value;
            Assert.InRange(armed, dueIn, dueIn + TimeSpan.FromMilliseconds(1));
            clock.Advance(dueIn - TimeSpan.FromTicks(1));
            Assert.Equal(0, fixture.Base.Inbox.PendingCount);
            clock.Advance(armed - dueIn + TimeSpan.FromTicks(1));
            while (fixture.Base.Inbox.PendingCount == 0 && service.IsRunning) await Task.Delay(10, stopping.Token);
            Assert.Equal(1, fixture.Base.Inbox.PendingCount);
            Assert.Null(service.FailureCode);
        }
        finally { await service.StopAsync(); }
    }

    [Fact(DisplayName = "RunDays Maintenance Arms Local Midnight And Decrements A Positive Binding Once")]
    public async Task DecrementsRunDaysAtMidnight()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        var catalog = source.Definitions.Read();
        var binding = catalog.Bindings.Single(value => value.Id == source.BindingA);
        var clock = new CompletionControlledClock();
        var now = clock.GetUtcNow();
        var change = new AutomationChanges(catalog.Revision, [], [], [], [binding with { RunDays = 2 }], [], [], []);
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "midnight-fixture", change), change, now);
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, clock.LocalTimeZone).DateTime);
        var midnight = ScheduleMinutePolicy.LocalDayStart(today.AddDays(1), clock.LocalTimeZone);
        var service = new PersistentScheduleService(source.Instance, source.Database, source.Lease,
            fixture.Resources, fixture.Lifecycle, fixture.Index, fixture.Service, clock, null, null);
        using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try
        {
            service.Start();
            while (clock.NextDelay is null && service.IsRunning) await Task.Delay(10, stopping.Token);
            var remaining = midnight - now;
            var armed = clock.NextDelay!.Value;
            Assert.InRange(armed, remaining, remaining + TimeSpan.FromMilliseconds(1));
            clock.Advance(remaining - TimeSpan.FromTicks(1));
            Assert.Equal(2, RunDays());
            var committed = source.Database.ScheduleChanged.Observe();
            clock.Advance(armed - remaining + TimeSpan.FromTicks(1));
            Assert.Equal(today.AddDays(1), DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), clock.LocalTimeZone).DateTime));
            await committed.WaitAsync(stopping.Token);
            Assert.Equal(1, RunDays());
            Assert.Null(service.FailureCode);
        }
        finally { await service.StopAsync(); }

        int RunDays() => source.Definitions.Read().Bindings.Single(value => value.Id == binding.Id).RunDays;
    }

    [Fact]
    public async Task DispatchesAcrossNotificationConfigDamageAndRepairInOneRuntime()
    {
        var clock = new CompletionControlledClock();
        using var fixture = new ScheduleNativeFixture(clock, nextMinute: true);
        var source = fixture.Source;
        using var config = new RuntimeConfigStore(source.Instance, true, null);
        var storage = new StorageAdmission(config, source.Database);
        var service = new PersistentScheduleService(source.Instance, source.Database, source.Lease, fixture.Base.Resources,
            fixture.Base.Lifecycle, fixture.Base.Index, fixture.Base.Service, clock, automaticAllowed: storage.AllowsAutomation, contracts: null)
        { Configuration = config };
        var path = Path.Combine(new RuntimeLayout(source.Instance).Config, "notifications.json");
        var original = File.ReadAllBytes(path);
        File.WriteAllText(path, "[");
        using var stopping = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        try
        {
            Assert.True(storage.AllowsAutomation());
            Assert.False(storage.AllowsNotifications());
            service.Start();
            await DispatchAt(fixture.TriggerUtc);
            Assert.False(storage.AllowsNotifications());

            File.WriteAllBytes(path, original);
            while (!storage.AllowsNotifications()) await Task.Delay(10, stopping.Token);
            await DispatchAt(fixture.TriggerUtc.AddDays(7));
            Assert.Null(service.FailureCode);
            Assert.True(service.IsRunning);
        }
        finally { await service.StopAsync(); }

        async Task DispatchAt(DateTimeOffset due)
        {
            var remaining = due - clock.GetUtcNow();
            while (clock.NextDelay is not { } delay || delay < remaining || delay - remaining > TimeSpan.FromMilliseconds(1))
            {
                Assert.True(service.IsRunning, service.FailureCode);
                await Task.Delay(10, stopping.Token);
            }
            clock.Advance(clock.NextDelay!.Value);
            while (fixture.Base.Inbox.PendingCount == 0)
            {
                Assert.True(service.IsRunning, service.FailureCode);
                await Task.Delay(10, stopping.Token);
            }
            Assert.NotNull(await fixture.Consumer.RunNextAsync(stopping.Token));
        }
    }

    [Fact(DisplayName = "A Busy Rollback Commit Keeps The Scheduler Alive And The Same Minute Resumes After Its Reader Closes")]
    public async Task RetriesBusyMetadata()
    {
        var clock = new Clock(); using var fixture = new ScheduleNativeFixture(clock); var source = fixture.Source;
        var service = new PersistentScheduleService(source.Instance, source.Database, source.Lease,
            fixture.Base.Resources, fixture.Base.Lifecycle, fixture.Base.Index, fixture.Base.Service, clock, null, null);
        try
        {
            using (var connection = DatabaseConnections.Open(source.Database.DatabasePath, readOnly: true, allowPooling: true))
            using (var transaction = connection.BeginTransaction(deferred: true))
            {
                using var command = connection.CreateCommand(); command.Transaction = transaction;
                command.CommandText = "SELECT count(*) FROM main.operations;"; _ = command.ExecuteScalar();
                service.Start();
                Assert.True(service.IsRunning); Assert.Null(service.FailureCode); Assert.True(fixture.Base.Index.Current.IsReady);
            }
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (fixture.Base.Count("schedule_state WHERE revision IS NOT NULL") != 1 && DateTime.UtcNow < deadline)
                await Task.Delay(50);
            Assert.Equal(1, fixture.Base.Count("schedule_state WHERE revision IS NOT NULL"));
            Assert.Null(service.FailureCode); Assert.True(service.IsRunning); Assert.True(fixture.Base.Index.Current.IsReady);
        }
        finally { await service.StopAsync(); }
    }

    [Fact]
    public async Task ReportsLoopFailure()
    {
        var clock = new Clock(); using var fixture = new ScheduleNativeFixture(clock); var source = fixture.Source;
        fixture.Base.Execute("CREATE TRIGGER main.fixture_schedule_failure BEFORE INSERT ON schedule_state WHEN NEW.revision IS NOT NULL BEGIN SELECT RAISE(ABORT,'fixture_schedule_failure'); END;");
        var service = new PersistentScheduleService(source.Instance, source.Database, source.Lease,
            fixture.Base.Resources, fixture.Base.Lifecycle, fixture.Base.Index, fixture.Base.Service, clock, null, null);
        try
        {
            service.Start(); await service.Completion.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(service.IsRunning); Assert.Equal("schedule_reconciliation_required:SqliteException", service.FailureCode);
            Assert.False(fixture.Base.Index.Current.IsReady);
        }
        finally { await service.StopAsync(); }
    }

    [Fact(DisplayName = "Empty Runtime Minutes Leave Persistent State Untouched Across Ticks And Restart")]
    public async Task SkipsEmptyMinutes()
    {
        using var fixture = new ExecutionAdmissionFixture(); var source = fixture.Source; var clock = new Clock();
        fixture.Execute("CREATE TRIGGER main.reject_empty_minute BEFORE INSERT ON schedule_state WHEN NEW.revision IS NOT NULL BEGIN SELECT RAISE(ABORT,'unexpected_empty_minute'); END;");
        var store = new ScheduleOccurrenceStore(source.Instance, source.Database, source.Lease, fixture.Resources, clock);
        var admission = new ScheduledExecutionAdmission(source.Instance, source.Database, source.Lease, fixture.Service, clock);
        var before = fixture.Count("operations");
        for (var restart = 0; restart < 2; restart++)
        {
            var runtime = new ScheduleRuntimeService(store, admission, clock, null, null, null, null, null, null, null, null); runtime.Initialize();
            for (var minute = 0; minute < 5; minute++)
            {
                await runtime.TickAsync(); await runtime.TickAsync(); clock.Now += TimeSpan.FromMinutes(1);
            }
            await runtime.StopAsync();
        }
        Assert.Equal(before, fixture.Count("operations")); Assert.Equal(0, fixture.Count("schedule_state WHERE revision IS NOT NULL"));
        Assert.Null(store.ReadCheckpoint().Watermark.HighestUtcMinute);
    }

    [Fact(DisplayName = "Automatic Update Idle Check Includes Unissued Startup Work Waiting Occurrences And The Upcoming Window")]
    public async Task RespectsWaitingWork()
    {
        var clock = new Clock(); using var fixture = new ScheduleNativeFixture(clock, nextMinute: true); var source = fixture.Source;
        var service = new PersistentScheduleService(source.Instance, source.Database, source.Lease,
            fixture.Base.Resources, fixture.Base.Lifecycle, fixture.Base.Index, fixture.Base.Service, clock, null, null);
        try
        {
            Assert.True(service.BlocksAutomaticUpdate(TimeSpan.Zero));
            new StartupQueueStore(source.Instance, source.Database, source.Lease, fixture.Base.Resources, clock).Commit();
            Assert.False(service.BlocksAutomaticUpdate(TimeSpan.Zero)); Assert.True(service.BlocksAutomaticUpdate(TimeSpan.FromMinutes(5)));
            clock.Now = fixture.TriggerUtc;
            var waiting = fixture.CommitOnly();
            var catalog = source.Definitions.Read();
            var change = new NexusPipeline.Core.Automation.AutomationChanges(catalog.Revision, [], [], [], [], [],
                [catalog.Schedules.Single() with { IsEnabled = false }], []);
            source.Definitions.Commit(NexusPipeline.Platform.Automation.AutomationDefinitionStore.Identity(Guid.NewGuid(), "idle-fixture", change), change, clock.Now);
            Assert.True(service.BlocksAutomaticUpdate(TimeSpan.FromMinutes(5)));
            fixture.Store.BlockWaiting(waiting, "schedule_source_unavailable");
            Assert.False(service.BlocksAutomaticUpdate(TimeSpan.FromMinutes(5)));
        }
        finally { await service.StopAsync(); }
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-10-23T10:00:00Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact(DisplayName = "A Stopped Service Cannot Start Another Loop With The Old Callback Cancellation Lifetime")]
    public async Task RejectsStoppedLoops()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        var service = new PersistentScheduleService(source.Instance, source.Database, source.Lease,
            fixture.Resources, fixture.Lifecycle, fixture.Index, fixture.Service, null, null, null);
        service.Start(); await service.StopAsync();
        var error = Assert.Throws<InvalidOperationException>(service.Start);
        Assert.Equal("schedule_service_stopped", error.Message);
        Assert.False(service.IsRunning); await service.StopAsync();
        Assert.Equal(0, fixture.Count("plugin_work_runs WHERE kind='scheduled'")); Assert.Equal(0, fixture.Count("attempt_receipts"));
    }
}
