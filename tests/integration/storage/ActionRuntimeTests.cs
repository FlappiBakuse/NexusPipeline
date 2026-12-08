using System.Diagnostics;
using System.Runtime.Versioning;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Scheduling;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ActionRuntimeTests
{
    [Fact(DisplayName = "A Real Sixty Second Countdown Invokes Only The Controlled Power Port After The Actual Run Has Restored")]
    public async Task WaitsForCountdown()
    {
        await using var fixture = new CompletionActionFixture();
        var (receipt, countdown) = await fixture.RunToCountdown();
        Assert.Equal(TimeSpan.FromSeconds(60), countdown.NotBeforeUtc - countdown.AcceptedAtUtc);
        Assert.Equal(0, fixture.Power.Calls);
        var accepted = await fixture.WaitFor(CompletionEffectPhase.Accepted, countdown.OperationId, seconds: 80);
        Assert.True(fixture.ActualClock.FirstTimestamp > 0);
        Assert.True((double)(fixture.Power.CalledTimestamp - fixture.ActualClock.FirstTimestamp) / Stopwatch.Frequency >= 60);
        Assert.Equal("fixture_os_request_accepted", accepted.ReasonCode);
        Assert.Equal(1, fixture.Power.Calls); Assert.Equal(AutomationCompletionAction.Shutdown, fixture.Power.Action);
        var exitWait = Stopwatch.StartNew();
        while (fixture.Exit.Requests == 0 && exitWait.Elapsed < TimeSpan.FromSeconds(3)) await Task.Delay(10);
        Assert.Equal(1, fixture.Exit.Requests);
        await WaitForCompletionIdle(fixture.Completion);
        var beforeReplay = fixture.Source.Snapshot();
        var pendingBeforeReplay = fixture.Completion.PendingOperationId;
        fixture.Completion.OnCommitted(receipt);
        await WaitForCompletionIdle(fixture.Completion);
        Assert.Null(fixture.Completion.FailureCode);
        Assert.Equal(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(accepted),
            System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(fixture.Completion.Read(countdown.OperationId)));
        Assert.Equal(pendingBeforeReplay, fixture.Completion.PendingOperationId);
        var afterReplay = fixture.Source.Snapshot();
        Assert.Equal(beforeReplay.Rows, afterReplay.Rows);
        Assert.Equal(beforeReplay.Files, afterReplay.Files);
        Assert.Equal(1, fixture.Power.Calls);
        Assert.Equal(1, fixture.Exit.Requests);
        Assert.Equal(receipt, new AttemptReceiptStore(fixture.Source.Database).Read(receipt.Facts.AttemptId));
    }

    internal static async Task WaitForCompletionIdle(CompletionActionService service)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (service.HasQueuedOrRunningPulse) await Task.Delay(10, deadline.Token);
    }
}
