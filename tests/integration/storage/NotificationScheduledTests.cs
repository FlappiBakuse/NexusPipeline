using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class NotificationScheduledTests
{
    [Theory(DisplayName = "The Actual Minute Tick Dispatches Saved Revisions And Publishes Only Its Bound Saved Notification Targets")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DispatchesSavedRevisions(bool savedTask)
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        await using var fixture = new NotificationScheduledFixture();
        if (savedTask) await fixture.SaveNotification(sink.Address);
        await fixture.Activate(); await fixture.Tick.TickAsync(); await fixture.PumpUntilResult();
        var state = Assert.Single(fixture.States());
        var submissionFailure = fixture.SubmissionFailure.Task.IsCompleted ? await fixture.SubmissionFailure.Task : null;
        Assert.Null(submissionFailure is null ? null : submissionFailure.GetType().Name + " " + submissionFailure.StackTrace);
        Assert.Equal("returned", state.Result!.Completion); Assert.Equal(BusinessOutcome.NotApplicable, state.Result.Returned!.Business);
        Assert.Equal(3, state.Source.PlansRevision); Assert.Equal(2, state.Source.Task.Revision);
        Assert.Equal(1, fixture.Effects); Assert.Equal(1, fixture.PlannedCalls); Assert.Equal(0, fixture.ComponentCalls);
        Assert.Equal(savedTask ? 1 : 0, fixture.Base.Count("notification_deliveries"));
        await fixture.Notifications.RunPassAsync(default);
        Assert.Equal(savedTask ? 1 : 0, sink.Requests.Count);
        await fixture.Tick.TickAsync(); await fixture.Notifications.RunPassAsync(default);
        Assert.Equal(1, fixture.Effects); Assert.Equal(1, fixture.Base.Count("plugin_work_runs WHERE kind='scheduled'"));
        Assert.Equal(savedTask ? 1 : 0, sink.Requests.Count);
        Assert.Equal(0, fixture.Base.Count("attempt_receipts")); Assert.Equal(0, fixture.Base.Count("run_records"));
        var source = fixture.Base.Source;
        var catalog = new NotificationCatalogService(source.Instance, source.Database, source.Lease, fixture.Base.Resources, null);
        var after = await catalog.SetMaximumAsync(Guid.NewGuid(), "local:scheduled-native", savedTask ? 1 : 0, 11, default);
        Assert.Equal(savedTask ? 2 : 1, after.Revision);
    }

    [Fact(DisplayName = "A Closed Scheduling Source Restores Its Own Notification Queue And Rejects A Different Run")]
    public async Task RestoresScheduledQueue()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        await using var fixture = new NotificationScheduledFixture();
        await fixture.SaveNotification(sink.Address);
        await fixture.Activate(); await fixture.Tick.TickAsync(); await fixture.PumpUntilResult();
        var source = fixture.Base.Source;
        await fixture.Notifications.DisposeAsync();

        var secrets = new SecretFieldService(source.Instance, source.Database, source.Lease, fixture.Base.Resources, fixture.Base.Index, new());
        await using var restarted = new NotificationRuntime(source.Instance, source.Database, new(), source.Lease,
            fixture.Base.Resources, secrets);
        restarted.InitializeStartup();
        await restarted.RunPassAsync(default); await restarted.RunPassAsync(default);
        Assert.Single(sink.Requests);
    }

    [Fact]
    public async Task ReadsOnlyCommittedProviderDocuments()
    {
        await using var fixture = new NotificationScheduledFixture { SubmitNotification = false };
        var reads = 0;
        fixture.AfterPlanSnapshot = () => { reads++; return Task.CompletedTask; };
        await fixture.Activate();
        var db = fixture.Base.Source.Database;
        db.ExtensionDocumentCommitted += fixture.Dispatch.DocumentCommitted;
        await fixture.Tick.TickAsync();
        await fixture.PumpUntilResult();
        Assert.Equal(1, reads);
        void Publish(string owner, bool rollback) => db.Write((connection, transaction) =>
        {
            var payload = new ExtensionDocumentRows.Payload("{}"u8.ToArray());
            var identity = ExtensionDocumentRows.Identity(Guid.NewGuid(), "fixture", owner, "tasks", 0, payload.Sha256);
            var result = ExtensionDocumentRows.Write(connection, transaction, identity, owner, "tasks", 0, payload);
            if (rollback) throw new IOException("rollback");
            return result;
        }, durable: true);
        var wake = fixture.Dispatch.Changed.Observe();
        Publish("other-extension", false);
        Assert.Throws<IOException>(() => Publish("scheduled-fixture", true));
        await fixture.Tick.TickAsync();
        Assert.False(wake.IsCompleted);
        Assert.Equal(1, reads);
        Publish("scheduled-fixture", false);
        Assert.True(wake.IsCompleted);
        await fixture.Tick.TickAsync();
        Assert.Equal(2, reads);
        Assert.Equal(1, fixture.PlannedCalls);
        db.ExtensionDocumentCommitted -= fixture.Dispatch.DocumentCommitted;
    }

    [Fact]
    public async Task RescansPlansWithoutReadmittingTheActiveOccurrence()
    {
        await using var fixture = new NotificationScheduledFixture { HoldCallback = true, SubmitNotification = false };
        await fixture.Activate();
        await fixture.Tick.TickAsync();
        await fixture.Started.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var active = Assert.Single(fixture.States());
        try
        {
            fixture.Dispatch.InvalidatePlans();
            await fixture.Tick.TickAsync();
            var pending = Assert.Single(fixture.States());
            Assert.Equal(active.Source.OperationId, pending.Source.OperationId);
            Assert.Null(pending.Result);
        }
        finally { fixture.CallbackGate.TrySetResult(); }
        await fixture.PumpUntilResult();
        Assert.Equal("returned", Assert.Single(fixture.States()).Result!.Completion);
        Assert.Equal(1, fixture.PlannedCalls);
        Assert.Equal(1, fixture.Effects);
    }

    [Fact(DisplayName = "An Actually Ended Unknown Callback Closes With Its Real Regressed Utc And Cannot Replay")]
    public async Task KeepsUnknownCompletion()
    {
        await using var fixture = new NotificationScheduledFixture {
            HoldCallback = true, ThrowAfterCallbackGate = true, SubmitNotification = false };
        await fixture.Activate(); await fixture.Tick.TickAsync();
        await fixture.Started.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var before = Assert.Single(fixture.States()); Assert.NotNull(before.Begin); Assert.Null(before.Result);
        fixture.Clock.Move(TimeSpan.FromMinutes(-1)); fixture.CallbackGate.TrySetResult();
        await fixture.PumpUntilResult();
        var state = Assert.Single(fixture.States());
        Assert.Equal("unknown", state.Result!.Completion); Assert.True(state.Result.WallClockRegressed);
        Assert.Equal(fixture.Clock.GetUtcNow(), state.Result.ObservedAtUtc);
        Assert.True(state.Result.ObservedAtUtc < state.Begin!.ObservedAtUtc);
        Assert.NotNull(state.Result.FinalConsumedMilliseconds);
        Assert.True(state.Result.FinalConsumedMilliseconds >= state.Begin.ConsumedMilliseconds);
        Assert.Equal(0, fixture.Base.Count("plugin_work_runs WHERE kind='scheduled' AND result_json IS NULL"));
        await fixture.Tick.TickAsync(); Assert.Equal(1, fixture.PlannedCalls); Assert.Equal(1, fixture.Effects);
        Assert.NotNull(fixture.Base.Lifecycle.RequestClose(Guid.NewGuid(), Guid.NewGuid()).Permit);
        Assert.Equal(0, fixture.Base.Count("attempt_receipts")); Assert.Equal(0, fixture.Base.Count("notification_deliveries"));
    }

}
