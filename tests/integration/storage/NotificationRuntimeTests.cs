using System.Runtime.Versioning;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Host.Lifecycle;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class NotificationRuntimeTests
{
    [Fact]
    public async Task WaitsForDeferredDeliveryDeadline()
    {
        var delivered = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sink = new NotificationHttpSink((_, _) =>
        {
            delivered.TrySetResult(DateTimeOffset.UtcNow);
            return Task.FromResult(new NotificationSinkReply(200, ""));
        });
        await using var fixture = new RuntimeFixture();
        await fixture.Save(sink.Address);
        var accepted = fixture.Enqueue();
        var source = fixture.Base.Source;
        var operation = new NotificationDeliveryEvidence(source.Instance, source.Database, new()).Read(accepted.Delivery).Document.OperationId;
        var due = DateTimeOffset.UtcNow.AddMilliseconds(1500);
        source.Database.Write((connection, transaction) =>
        {
            using var command = DatabaseConnections.Command(connection, transaction,
                "UPDATE main.notification_deliveries SET next_attempt_at_utc_ticks=$0 WHERE operation_id=$1;",
                due.UtcTicks, operation.ToString("D"));
            Assert.Equal(1, command.ExecuteNonQuery());
            return true;
        }, false);
        fixture.Runtime.Start();
        var received = await delivered.Task.WaitAsync(TimeSpan.FromSeconds(12));
        Assert.InRange(received, due, due.AddSeconds(2));
    }

    [Fact]
    public async Task PublishesTaskConfigurationAndDurableDeliveryStates()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        await using var fixture = new RuntimeFixture();
        await fixture.Save(sink.Address);
        var source = fixture.Base.Source;
        var saved = NotificationConfigDocument.Read(source.Instance);
        var task = Assert.Single(saved.Tasks);
        var channel = Assert.Single(saved.Channels);
        Assert.Equal(task.ChannelId, channel.Id);
        Assert.NotEqual(Guid.Empty, channel.Secrets["webhook-url"]);
        var bytes = File.ReadAllText(Path.Combine(new RuntimeLayout(source.Instance).Config, "notifications.json"));
        Assert.DoesNotContain(sink.Address.AbsoluteUri, bytes, StringComparison.Ordinal);

        var accepted = fixture.Enqueue();
        var delivery = new NotificationDeliveryEvidence(source.Instance, source.Database, new()).Read(accepted.Delivery);
        using var state = source.Lease.OpenState().Open();
        Assert.Equal(NotificationDeliveryState.Queued, NotificationDispatchLedger.Read(state, null, delivery.Document.OperationId)!.State);
        await fixture.Runtime.RunPassAsync(default);
        Assert.Equal(NotificationDeliveryState.Succeeded, NotificationDispatchLedger.Read(state, null, delivery.Document.OperationId)!.State);
        Assert.Single(sink.Requests);
    }
    [Fact]
    public async Task ReadsExternalTaskEditsAndFreezesQueuedInputs()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        await using var fixture = new RuntimeFixture();
        await fixture.Save(sink.Address);
        var source = fixture.Base.Source;
        var path = Path.Combine(new RuntimeLayout(source.Instance).Config, NotificationConfigDocument.FileName);
        var document = NotificationConfigDocument.Read(source.Instance);
        var first = fixture.Enqueue();
        Assert.False(File.Exists(Path.Combine(source.Instance.RuntimeRoot, first.Delivery.RelativePath)));
        var changed = document with
        {
            Tasks = [document.Tasks[0] with { Name = "Externally edited" }],
            Channels = [document.Channels[0] with { Configuration = document.Channels[0].Configuration with { TimeoutSeconds = 2 } }]
        };
        File.WriteAllBytes(path, RuntimeDocumentFile.Encode(changed));
        var second = fixture.Enqueue();
        Assert.False(File.Exists(Path.Combine(source.Instance.RuntimeRoot, second.Delivery.RelativePath)));
        var evidence = new NotificationDeliveryEvidence(source.Instance, source.Database, new());
        var codec = new NotificationCatalogCodec(source.Instance);
        Assert.Equal("runtime task", Assert.Single(codec.Read(evidence.Read(first.Delivery).Document.Catalog).Catalog.Tasks).Name);
        var updated = Assert.Single(codec.Read(evidence.Read(second.Delivery).Document.Catalog).Catalog.Tasks);
        Assert.Equal("Externally edited", updated.Name);
        Assert.Equal(2, updated.Configuration.TimeoutSeconds);
        File.WriteAllText(path, "[");
        Assert.ThrowsAny<IOException>(() => fixture.Enqueue());
        Assert.Equal("[", File.ReadAllText(path));
        File.WriteAllBytes(path, RuntimeDocumentFile.Encode(changed));
        await fixture.Runtime.RunPassAsync(default);
        Assert.Equal(2, sink.Requests.Count);
        Assert.False(fixture.Runtime.HasPendingActivity);
    }

    [Fact]
    public async Task QueuedNotificationWaitsForTheConfigurationToBeRepaired()
    {
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var sink = new NotificationHttpSink((_, _) =>
        {
            delivered.TrySetResult();
            return Task.FromResult(new NotificationSinkReply(200, ""));
        });
        await using var fixture = new RuntimeFixture();
        await fixture.Save(sink.Address);
        var accepted = fixture.Enqueue();
        var source = fixture.Base.Source;
        var operation = new NotificationDeliveryEvidence(source.Instance, source.Database, new()).Read(accepted.Delivery).Document.OperationId;
        using var config = new RuntimeConfigStore(source.Instance, true, null);
        config.Changed += source.Database.NotifyAdmissionChanged;
        var storage = new StorageAdmission(config, source.Database);
        fixture.Runtime.AutomaticAllowed = storage.AllowsNotifications;
        var path = Path.Combine(new RuntimeLayout(source.Instance).Config, NotificationConfigDocument.FileName);
        var original = File.ReadAllBytes(path);
        File.WriteAllText(path, "[");
        Assert.False(storage.AllowsNotifications());
        await fixture.Runtime.RunPassAsync(default);
        using (var state = source.Database.Open())
            Assert.Equal(NotificationDeliveryState.Queued, NotificationDispatchLedger.Read(state, null, operation)!.State);
        Assert.Empty(sink.Requests);
        Assert.True(fixture.Base.Index.Current.IsReady);

        fixture.Runtime.Start();
        File.WriteAllBytes(path, original);
        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Single(sink.Requests);
        Assert.Null(fixture.Runtime.FailureCode);
    }

    [Fact(DisplayName = "An Idle Notification Worker Wakes For Each Committed Queue Registration Without Duplicating Delivery")]
    public async Task WakesForCommittedWork()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        await using var fixture = new RuntimeFixture();
        fixture.Runtime.Start();
        await fixture.Save(sink.Address);
        for (var expected = 1; expected <= 2; expected++)
        {
            _ = fixture.Enqueue();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (sink.Requests.Count < expected || fixture.Runtime.HasPendingActivity)
                await Task.Delay(20, timeout.Token);
            Assert.Equal(expected, sink.Requests.Count);
            Assert.Null(fixture.Runtime.FailureCode);
        }
        Assert.True(fixture.Base.Index.Current.IsReady);
    }

    [Fact(DisplayName = "Startup Defers Missing Historical Registration While Keeping Queue Ownership And Exact Once Delivery")]
    public async Task BackfillsAfterStartup()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        var input = new NotificationTaskInput("historical receipt", "", NotificationTaskKind.Webhook, true,
            NotificationChannelConfiguration.Default with { WebhookKind = NotificationWebhookKind.Generic,
                WebhookTemplate = "{\"text\":{text}}" });
        using var fixture = new NotificationReceiptFixture(input);
        var source = fixture.Source;
        using var url = new SecretValue(sink.Address.AbsoluteUri);
        await fixture.Execute(edits: [new(NotificationSecretField.WebhookUrl, 0, SecretDisposition.Set, url)],
            terminalObserver: new NexusPipeline.Platform.Execution.ExecutionRecordProjection(source.Instance,
                source.Database, new(), source.Lease, new(source.Instance, source.Database, new())), readSnapshot: false);
        await using var runtime = new NotificationRuntime(source.Instance, source.Database, new(), source.Lease,
            fixture.Base.Resources, fixture.Base.Index,
            new(source.Instance, source.Database, source.Lease, fixture.Base.Resources, fixture.Base.Index, new()));
        runtime.InitializeStartup(null);
        Assert.Equal(0, fixture.Count("notification_receipt_sources"));
        Assert.True(runtime.HasPendingActivity);
        Assert.Null(fixture.Base.Lifecycle.RequestClose(Guid.NewGuid(), Guid.NewGuid()).Permit);
        await runtime.RunPassAsync(default);
        Assert.Equal(1, fixture.Count("notification_receipt_sources"));
        Assert.False(runtime.HasPendingActivity);
        Assert.Single(sink.Requests);
        await runtime.RunPassAsync(default);
        Assert.Single(sink.Requests);
        Assert.True(fixture.Base.Index.Current.IsReady);
    }

    [Theory(DisplayName = "Actual Notification Runtime Protects Drain Until Acknowledgement And Keeps Unknown Pending")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DrainsPendingAcknowledgement(bool timeout)
    {
        await using var sink = new NotificationHttpSink(async (_, cancellation) =>
        {
            if (timeout) await Task.Delay(TimeSpan.FromSeconds(30), cancellation);
            return new(200, "");
        });
        await using var fixture = new RuntimeFixture();
        await fixture.Save(sink.Address);
        var accepted = fixture.Enqueue();
        var session = Guid.NewGuid();
        Assert.Null(fixture.Base.Lifecycle.RequestClose(session, Guid.NewGuid()).Permit);
        await fixture.Runtime.RunPassAsync(default);
        Assert.Single(sink.Requests);
        Assert.Equal(timeout, fixture.Runtime.HasPendingActivity);
        Assert.Equal(timeout, fixture.Base.Lifecycle.RequestClose(session, Guid.NewGuid()).Permit is null);
        await fixture.Runtime.RunPassAsync(default);
        Assert.Single(sink.Requests);
        Assert.Equal(0, fixture.Base.Count("attempt_receipts"));
        var snapshot = new NotificationDeliveryEvidence(fixture.Base.Source.Instance, fixture.Base.Source.Database, new()).Read(accepted.Delivery);
        Assert.Equal("savedTaskTest", snapshot.Document.Source.Kind);
    }

    [Fact(DisplayName = "Runtime Publishes An Owned Acknowledgement After Sql Recovery Without Resending")]
    public async Task ReplaysOwnedAcknowledgement()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        await using var fixture = new RuntimeFixture();
        await fixture.Save(sink.Address); _ = fixture.Enqueue();
        _ = fixture.Base.Source.Lease.OpenState();
        fixture.Base.Execute("CREATE TRIGGER main.fail_runtime_notify_result BEFORE UPDATE OF terminal_json ON notification_deliveries WHEN NEW.terminal_json IS NOT NULL BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        try
        {
            await fixture.Runtime.RunPassAsync(default);
            Assert.True(fixture.Runtime.HasPendingActivity);
            Assert.Single(sink.Requests);
            Assert.Null(fixture.Base.Resources.TryAcquire(Guid.NewGuid(), [new("secrets:fields", ResourceClaimMode.Mutation)]).Lease);
        }
        finally { fixture.Base.Execute("DROP TRIGGER main.fail_runtime_notify_result;"); }
        await fixture.Runtime.RunPassAsync(default);
        Assert.False(fixture.Runtime.HasPendingActivity); Assert.Single(sink.Requests);
        Assert.NotNull(fixture.Base.Lifecycle.RequestClose(Guid.NewGuid(), Guid.NewGuid()).Permit);
    }

    [Fact(DisplayName = "An Empty Tampered Pending Index Cannot Release Actual Notification Activity")]
    public async Task RejectsTamperedIndex()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        await using var fixture = new RuntimeFixture();
        await fixture.Save(sink.Address); _ = fixture.Enqueue();
        fixture.Base.Execute("UPDATE main.notification_deliveries SET state='Sent';");
        Assert.Throws<IOException>(() => fixture.Runtime.TryReleaseSettled());
        Assert.True(fixture.Runtime.HasPendingActivity); Assert.Empty(sink.Requests);
        Assert.Null(fixture.Base.Lifecycle.RequestClose(Guid.NewGuid(), Guid.NewGuid()).Permit);
    }

    [Fact(DisplayName = "Notification Activity Stays Held When A Waiting Row Is Restored Before The Release Snapshot")]
    public async Task KeepsWaitingWhenProjectionRecovers()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        await using var fixture = new RuntimeFixture();
        await fixture.Save(sink.Address);
        _ = fixture.Enqueue();
        var source = fixture.Base.Source;
        source.Lease.BindDatabase(source.Database);
        var path = source.Database.DatabasePath;
        var saved = new object[3];
        SQLitePCL.sqlite3 handle;
        using (var connection = DatabaseConnections.Open(path, readOnly: true, allowPooling: true))
        using (var command = DatabaseConnections.Command(connection, null,
            "SELECT operation_id,source_operation_id,state FROM main.notification_deliveries;"))
        using (var row = command.ExecuteReader())
        {
            Assert.True(row.Read());
            Assert.Equal(3, row.GetValues(saved));
            Assert.False(row.Read());
        }
        fixture.Base.Execute("UPDATE main.notification_deliveries SET state='Sent';");
        using (var connection = DatabaseConnections.Open(path, readOnly: true, allowPooling: true)) handle = connection.Handle!;

        var restored = false;
        Exception? restoreError = null;
        SQLitePCL.strdelegate_trace restore = (_, sql) =>
        {
            if (restored || restoreError is not null || !sql.StartsWith("BEGIN", StringComparison.Ordinal)) return;
            try
            {
                using var writer = DatabaseConnections.Open(path, allowPooling: false, readOnly: false);
                using var insert = DatabaseConnections.Command(writer, null,
                    "UPDATE main.notification_deliveries SET state=$2 WHERE operation_id=$0 AND source_operation_id=$1;", saved);
                restored = insert.ExecuteNonQuery() == 1;
            }
            catch (Exception error) { restoreError = error; }
        };
        SQLitePCL.raw.sqlite3_trace(handle, restore, null);
        bool released;
        try { released = fixture.Runtime.TryReleaseSettled(); }
        finally { SQLitePCL.raw.sqlite3_trace(handle, (SQLitePCL.strdelegate_trace?)null, null); }
        Assert.Null(restoreError);
        Assert.True(restored);
        Assert.False(released);
        Assert.True(fixture.Runtime.HasPendingActivity);
        Assert.Empty(sink.Requests);
        Assert.Null(fixture.Base.Lifecycle.RequestClose(Guid.NewGuid(), Guid.NewGuid()).Permit);
    }

    [Fact(DisplayName = "Startup Loads The Saved Test Queue Before Granting Close And Delivers Once")]
    public async Task LoadsStartupQueue()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        await using var fixture = new RuntimeFixture();
        await fixture.Save(sink.Address); _ = fixture.Enqueue();
        await fixture.Runtime.DisposeAsync();
        fixture.Runtime = fixture.NewRuntime(); fixture.Runtime.InitializeStartup(null);
        Assert.True(fixture.Runtime.HasPendingActivity);
        var session = Guid.NewGuid();
        Assert.Null(fixture.Base.Lifecycle.RequestClose(session, Guid.NewGuid()).Permit);
        await fixture.Runtime.RunPassAsync(default);
        Assert.NotNull(fixture.Base.Lifecycle.RequestClose(session, Guid.NewGuid()).Permit);
        Assert.Single(sink.Requests);
    }

    [Fact(DisplayName = "An Actual Execution Can Register Its Notification After Drain Has Started")]
    public async Task RegistersDuringDrain()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        var input = new NotificationTaskInput("runtime execution", "", NotificationTaskKind.Webhook, true,
            NotificationChannelConfiguration.Default with { WebhookKind = NotificationWebhookKind.Generic, WebhookTemplate = "{\"text\":{text}}" });
        using var fixture = new NotificationReceiptFixture(input);
        var source = fixture.Source;
        await using var runtime = new NotificationRuntime(source.Instance, source.Database, new(), source.Lease,
            fixture.Base.Resources, fixture.Base.Index,
            new(source.Instance, source.Database, source.Lease, fixture.Base.Resources, fixture.Base.Index, new()));
        runtime.InitializeStartup(null);
        var session = Guid.NewGuid();
        using var url = new SecretValue(sink.Address.AbsoluteUri);
        await fixture.Execute(edits: [new(NotificationSecretField.WebhookUrl, 0, SecretDisposition.Set, url)],
            terminalObserver: runtime, afterAccept: () => Assert.Null(fixture.Base.Lifecycle.RequestClose(session, Guid.NewGuid()).Permit));
        Assert.True(runtime.HasPendingActivity);
        Assert.Null(fixture.Base.Lifecycle.RequestClose(session, Guid.NewGuid()).Permit);
        await runtime.RunPassAsync(default);
        Assert.Single(sink.Requests); Assert.False(runtime.HasPendingActivity);
        Assert.NotNull(fixture.Base.Lifecycle.RequestClose(session, Guid.NewGuid()).Permit);
        Assert.Equal(1, fixture.Count("run_records")); Assert.Equal(1, fixture.Count("attempt_receipts"));
    }

    [Fact(DisplayName = "A Registration Epoch Change Prevents A Concurrent Empty Release")]
    public void RechecksRegistrationEpoch()
    {
        using var fixture = new ExecutionAdmissionFixture();
        using var owner = new QueueActivityOwner(fixture.Resources, null);
        using (var root = fixture.Resources.TryAcquire(Guid.NewGuid(), [new("notifications:queue", ResourceClaimMode.Mutation)]).Lease)
        { Assert.NotNull(root); owner.Ensure(root); }
        var epoch = Assert.IsType<long>(owner.ReadReleaseEpoch());
        using (owner.BeginRegistration())
        { Assert.Null(owner.ReadReleaseEpoch()); Assert.False(owner.TryRelease(epoch)); }
        Assert.False(owner.TryRelease(epoch)); Assert.True(owner.IsActive);
        Assert.True(owner.TryRelease(Assert.IsType<long>(owner.ReadReleaseEpoch())));
        Assert.False(owner.IsActive);
    }

    [Fact(DisplayName = "Settling And Restarting Keep Ended Notifications Unread While Explicit Diagnosis Still Validates Them")]
    public async Task SettlesCurrentActivity()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        await using var fixture = new RuntimeFixture();
        await fixture.Save(sink.Address); var first = fixture.Enqueue();
        await fixture.Runtime.RunPassAsync(default);
        Assert.False(fixture.Runtime.HasPendingActivity); Assert.Single(sink.Requests);
        using (var historical = fixture.Base.Source.Lease.OpenState().Open())
        using (var corrupt = DatabaseConnections.Command(historical, null,
            "UPDATE notification_deliveries SET document_json=X'7B7D' WHERE sha256=$0;", first.Delivery.Sha256))
            Assert.Equal(1, corrupt.ExecuteNonQuery());
        _ = fixture.Enqueue(); await fixture.Runtime.RunPassAsync(default);
        Assert.False(fixture.Runtime.HasPendingActivity); Assert.Equal(2, sink.Requests.Count);
        await using var restart = fixture.NewRuntime();
        restart.InitializeStartup(null);
        Assert.False(restart.HasPendingActivity);
        var source = fixture.Base.Source;
        Assert.Throws<IOException>(() => DeliveryReferenceIndex.VerifyReadOnly(source.Instance, source.Database, new()));
        Assert.Equal(2, sink.Requests.Count);
    }

    private sealed class RuntimeFixture : IAsyncDisposable
    {
        internal ExecutionAdmissionFixture Base { get; } = new();
        internal NotificationRuntime Runtime { get; set; }
        private readonly Guid _task = Guid.NewGuid();
        internal RuntimeFixture() { Runtime = NewRuntime(); Runtime.InitializeStartup(null); }
        internal NotificationRuntime NewRuntime()
        {
            var source = Base.Source;
            return new(source.Instance, source.Database, new(), source.Lease, Base.Resources, Base.Index,
                new(source.Instance, source.Database, source.Lease, Base.Resources, Base.Index, new()));
        }
        internal async Task Save(Uri address)
        {
            var source = Base.Source;
            var catalog = new NotificationCatalogService(source.Instance, source.Database, source.Lease, Base.Resources, Base.Index, new(), null);
            using var url = new SecretValue(address.AbsoluteUri);
            _ = await catalog.SaveAsync(Guid.NewGuid(), "local:runtime-fixture", 0, _task, 0,
                new("runtime task", "", NotificationTaskKind.Webhook, true, NotificationChannelConfiguration.Default with {
                    TimeoutSeconds = 1, WebhookKind = NotificationWebhookKind.Generic, WebhookTemplate = "{\"text\":{text}}" }),
                [new(NotificationSecretField.WebhookUrl, 0, SecretDisposition.Set, url)], default);
        }
        internal TaskTestAcceptance Enqueue()
        {
            var operation = Guid.NewGuid();
            using var root = Base.Resources.TryAcquire(operation, TaskTestService.AdmissionClaims).Lease;
            Assert.NotNull(root);
            var document = NotificationConfigDocument.Read(Base.Source.Instance);
            var task = document.Tasks.Single(item => item.Id == _task);
            return Runtime.EnqueueSavedTest(root, operation, "local:runtime-fixture", document.Revision, _task, task.Revision);
        }
        public async ValueTask DisposeAsync() { await Runtime.DisposeAsync(); Base.Dispose(); }
    }
}
