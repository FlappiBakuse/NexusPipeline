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
    [DllImport("user32.dll")]
    private static extern IntPtr SendMessageTimeoutW(IntPtr window, uint message, UIntPtr parameter, IntPtr payload,
        uint flags, uint milliseconds, out UIntPtr result);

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

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.Parse("2026-10-23T10:00:00Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }

}
