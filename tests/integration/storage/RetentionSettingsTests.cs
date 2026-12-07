using System.Runtime.Versioning;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Records;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Settings;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class RetentionSettingsTests
{
    [Fact(DisplayName = "Unknown Delivery Keeps Its Own Run While Unrelated Expired History Still Retires")]
    public async Task RetiresBesideUnknownDelivery()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        await using var fixture = new NotificationExecutionFixture(sink.Address);
        using var url = new NexusPipeline.Core.Secrets.SecretValue(sink.Address.AbsoluteUri);
        await fixture.Execute(new("notification", "", NexusPipeline.Core.Notifications.NotificationTaskKind.Webhook, true,
            NexusPipeline.Core.Notifications.NotificationChannelConfiguration.Default),
            [new(NexusPipeline.Core.Secrets.NotificationSecretField.WebhookUrl, 0, NexusPipeline.Core.Secrets.SecretDisposition.Set, url)]);
        var source = fixture.Source;
        var queue = new NotificationDeliveryService(source.Database);
        var pending = queue.Next() ?? throw new IOException("fixture_delivery_missing");
        Assert.NotNull(queue.Claim(pending.Id, DateTimeOffset.UtcNow));
        fixture.Runtime.InitializeStartup();
        var original = new OperationStateStore(source.Instance, new()).Read(fixture.Receipt.JournalId).Export();
        var catalog = source.Definitions.Read();
        var binding = catalog.Bindings.Single(item => item.Id == source.OtherBinding);
        var change = new AutomationChanges(catalog.Revision, [], [], [],
            [binding with { NotifyEnabled = false, NotificationTaskIds = [] }], [], [], []);
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), ExecutionSequentialFixture.Subject, change),
            change, DateTimeOffset.UtcNow);
        var projection = new ExecutionRecordProjection(source.Instance, source.Database, new(), source.Lease,
            new(source.Instance, source.Database, new()));
        var consumer = new ExecutionRuntimeConsumer(source.Instance, source.Database, new(), source.Lease,
            fixture.Base.Resources, fixture.Base.Index, fixture.Base.Inbox, projection, null, null);
        _ = fixture.Base.Service.Start(Guid.NewGuid(), ExecutionSequentialFixture.Subject,
            source.Request(new BindingTarget(source.OtherBinding)), DateTimeOffset.UtcNow);
        var unrelated = Assert.IsType<AttemptReceipt>(await consumer.RunNextAsync(default));
        var saved = source.Settings.Read();
        var retentionChange = new HostSettingsChange(saved.Revision, saved.Values with { HistoryRetentionDays = 1 });
        source.Settings.Commit(HostSettingsStore.Identity(Guid.NewGuid(), "retention-fixture", retentionChange), retentionChange, DateTimeOffset.UtcNow);
        var service = new RunRetentionService(source.Instance, source.Database, new(), source.Lease, fixture.Base.Resources, fixture.Base.Index);
        var retention = new RecordHistoryRetention(source.Database, service, new Clock { Now = DateTimeOffset.UtcNow.AddDays(2) });
        var history = new AttemptHistoryReader(source.Database, null);
        for (var index = 0; index < 12 && history.ReadPage(new(unrelated.Facts.RunId, 0, 50)).Items.Count != 0; index++) retention.Tick();
        Assert.Empty(history.ReadPage(new(unrelated.Facts.RunId, 0, 50)).Items);
        Assert.Equal(fixture.Receipt.Facts.RunId, Assert.Single(new RunRecordStore(source.Database).ReadPage(new(50, default, default, default, null, default, default, default, global::NexusPipeline.Core.Records.RecordScope.All)).Items).FinalAttempt.RunId);
        Assert.Null(queue.Next());
        Assert.Equal(original, new OperationStateStore(source.Instance, new()).Read(fixture.Receipt.JournalId).Export());
        Assert.Equal(fixture.Receipt, new AttemptReceiptStore(source.Database).Read(fixture.Receipt.Facts.AttemptId));
    }

    [Fact(DisplayName = "Automatic Retention Leaves Accepted Execution Untouched And Resumes The Same Expired Run When Idle")]
    public async Task DefersAcceptedExecution()
    {
        using var fixture = await RecordRetirementFixture.CreateAsync(); var source = fixture.Source;
        var saved = source.Settings.Read();
        var change = new HostSettingsChange(saved.Revision, saved.Values with { HistoryRetentionDays = 1 });
        source.Settings.Commit(HostSettingsStore.Identity(Guid.NewGuid(), "retention-fixture", change), change, DateTimeOffset.UtcNow);
        _ = fixture.Hooks.Base.Service.Start(Guid.NewGuid(), ExecutionHooksFixture.Subject,
            source.Request(new BindingTarget(source.BindingA)), DateTimeOffset.UtcNow);
        var retention = new RecordHistoryRetention(source.Database, fixture.Retirement,
            new Clock { Now = DateTimeOffset.UtcNow.AddDays(2) });
        var before = source.Snapshot(); var sequence = source.Database.CommitSequence;
        retention.Tick(); retention.Tick();
        Assert.Null(retention.FailureCode);
        var after = source.Snapshot();
        Assert.Equal(before.Rows, after.Rows); Assert.Equal(before.Files, after.Files);
        Assert.Equal(sequence, source.Database.CommitSequence);
        Assert.NotNull(await fixture.Hooks.Consumer.RunNextAsync(default));
        var records = new RunRecordStore(source.Database);
        for (var index = 0; index < 12 && records.ReadPage(new(50, default, default, default, null, default, default, default, global::NexusPipeline.Core.Records.RecordScope.All)).Items.Count != 0; index++) retention.Tick();
        Assert.Null(retention.FailureCode); Assert.Empty(records.ReadPage(new(50, default, default, default, null, default, default, default, global::NexusPipeline.Core.Records.RecordScope.All)).Items);
        Assert.Equal(fixture.Receipt, new AttemptReceiptStore(source.Database).Read(fixture.Receipt.Facts.AttemptId));
        Assert.Equal(1, fixture.Hooks.Base.Count("run_records"));
    }

    [Fact(DisplayName = "Saved Retention Days Expire Actual History And Raw Content Without Removing Recovery Facts")]
    public async Task ExpiresDisplayContent()
    {
        using var fixture = await RecordRetirementFixture.CreateAsync(); var source = fixture.Source;
        var clock = new Clock { Now = DateTimeOffset.UtcNow.AddDays(2) };
        var retention = new RecordHistoryRetention(source.Database, fixture.Retirement, clock);
        var records = new RunRecordStore(source.Database);
        retention.Tick(); Assert.Single(records.ReadPage(new(50, default, default, default, null, default, default, default, global::NexusPipeline.Core.Records.RecordScope.All)).Items);
        Assert.Equal(0, fixture.Hooks.Base.Count("run_media_retirements"));
        var before = source.Settings.Read(); var change = new HostSettingsChange(before.Revision, before.Values with { HistoryRetentionDays = 1 });
        source.Settings.Commit(HostSettingsStore.Identity(Guid.NewGuid(), "retention-fixture", change), change, DateTimeOffset.UtcNow);
        for (var index = 0; index < 12 && records.ReadPage(new(50, default, default, default, null, default, default, default, global::NexusPipeline.Core.Records.RecordScope.All)).Items.Count != 0; index++) retention.Tick();
        Assert.Null(retention.FailureCode); Assert.Empty(records.ReadPage(new(50, default, default, default, null, default, default, default, global::NexusPipeline.Core.Records.RecordScope.All)).Items);
        Assert.Empty(new AttemptHistoryReader(source.Database, null).ReadPage(new(fixture.Receipt.Facts.RunId, 0, 50)).Items);
        Assert.Equal(fixture.Receipt, new AttemptReceiptStore(source.Database).Read(fixture.Receipt.Facts.AttemptId));
        Assert.Equal(1, fixture.Hooks.Base.Count("run_records"));
        Assert.All(fixture.Items, item => Assert.Equal(RecordContentAvailability.Retired, item.ContentAvailability));
        var commits = source.Database.CommitSequence; retention.Tick(); retention.Tick();
        Assert.Equal(commits, source.Database.CommitSequence);
    }

    [Fact(DisplayName = "Pending Notifications Defer Automatic Retention Without Changing Expired History")]
    public async Task KeepsPendingNotifications()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        await using var fixture = new NotificationExecutionFixture(sink.Address);
        using var url = new NexusPipeline.Core.Secrets.SecretValue(sink.Address.AbsoluteUri);
        await fixture.Execute(new("notification", "", NexusPipeline.Core.Notifications.NotificationTaskKind.Webhook, true,
            NexusPipeline.Core.Notifications.NotificationChannelConfiguration.Default),
            [new(NexusPipeline.Core.Secrets.NotificationSecretField.WebhookUrl, 0, NexusPipeline.Core.Secrets.SecretDisposition.Set, url)]);
        var source = fixture.Source;
        var clock = new Clock { Now = DateTimeOffset.UtcNow.AddDays(8) };
        var service = new RunRetentionService(source.Instance, source.Database, new(), source.Lease, fixture.Base.Resources, fixture.Base.Index);
        var retention = new RecordHistoryRetention(source.Database, service, clock);
        var before = source.Snapshot(); retention.Tick();
        Assert.Null(retention.FailureCode);
        var after = source.Snapshot();
        Assert.Equal(before.Rows, after.Rows); Assert.Equal(before.Files, after.Files);
        Assert.Single(new RunRecordStore(source.Database).ReadPage(new(50, default, default, default, null, default, default, default, global::NexusPipeline.Core.Records.RecordScope.All)).Items);
        Assert.Equal(0, fixture.Base.Count("run_media_retirements"));
    }

    [Fact(DisplayName = "Cross Midnight Runs Keep Their Starting Folder Until The End Date Expires And Reading Releases It")]
    public async Task RetiresCrossMidnightAfterReaderCloses()
    {
        using var fixture = await RecordRetirementFixture.CreateAsync();
        var source = fixture.Source;
        var run = fixture.Receipt.Facts.RunId;
        var summary = Assert.IsType<RunSummary>(RunSummaryArchive.ReadIndexed(source.Instance, run));
        var endDay = summary.StartedAt.Date.AddDays(1);
        var finished = new DateTimeOffset(endDay.AddMinutes(1), TimeZoneInfo.Local.GetUtcOffset(endDay)).ToUniversalTime();
        RunSummaryArchive.Publish(source.Instance, summary with
        {
            EndDate = DateOnly.FromDateTime(endDay),
            Record = summary.Record with { EndedAt = finished }
        });
        var saved = source.Settings.Read();
        var change = new HostSettingsChange(saved.Revision, saved.Values with { HistoryRetentionDays = 1 });
        source.Settings.Commit(HostSettingsStore.Identity(Guid.NewGuid(), "retention-fixture", change), change, DateTimeOffset.UtcNow);
        var clock = new Clock { Now = finished };
        var retention = new RecordHistoryRetention(source.Database, fixture.Retirement, clock);
        var item = fixture.Items[0];
        var original = Assert.Single(summary.Attempts[0].Logs, log => log.Key == item.Key);
        var path = RunLogFile.PathFor(source.Instance, original.Output.RelativePath);
        Assert.StartsWith("data/logs/runs/" + summary.StartedAt.ToString("yyyy-MM-dd") + "/", original.Output.RelativePath);
        retention.Tick();
        Assert.True(File.Exists(path));

        clock.Now = finished.AddDays(1);
        using (var reader = fixture.Logs.OpenOriginal(item.Key, item.SnapshotSha256))
        {
            for (var index = 0; index < 3; index++) retention.Tick();
            Assert.Equal("record_retirement_media_in_use", retention.FailureCode);
            Assert.True(File.Exists(path));
        }
        for (var index = 0; index < 3 && File.Exists(path); index++) retention.Tick();
        Assert.False(File.Exists(path));
        Assert.Equal(RecordContentAvailability.Retired, fixture.Items[0].ContentAvailability);
        Assert.Equal(DateOnly.FromDateTime(endDay), RunSummaryArchive.ReadIndexed(source.Instance, run)!.EndDate);
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
