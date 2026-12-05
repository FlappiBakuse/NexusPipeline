using System.Text.Json;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Records;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Media;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ImageCatalogTests
{
    [Fact(DisplayName = "An Actual Attempt Keeps Its Original Images Before Any Final Record And Metadata Publication Never Opens Png")]
    public async Task PagesAcceptedImages()
    {
        var fixture = new PcStageFixture(hooks: false, nativeWindow: true);
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
            var source = fixture.Source;
            var original = new OperationStateStore(source.Instance, new()).Read(receipt.JournalId).Export();
            var reader = new ImageCatalogReader(source.Instance, source.Database);
            var row = Assert.Single(reader.ReadPage(new(receipt.Facts.RunId, receipt.Facts.AttemptId, -1, 50)).Items);
            Assert.Equal(RunImageOutcome.Captured, row.Outcome);
            Assert.Equal(receipt.Facts.AttemptId, row.Key.AttemptId);
            Assert.NotNull(row.ImageSha256); Assert.NotNull(row.RootSha256);
            Assert.Equal(0, fixture.Base.Count("run_records")); Assert.Equal(0, fixture.Base.Count("record_assets"));
            var indexed = Assert.Single(RunImageIndex.Read(source.Instance, receipt.Facts.RunId, receipt.Facts.AttemptId));
            var path = RunImageIndex.PathFor(source.Instance, indexed.RelativePath!);
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Equal(row, Assert.Single(reader.ReadPage(new(receipt.Facts.RunId, receipt.Facts.AttemptId, -1, 50)).Items));
                new ExecutionRecordProjection(source.Instance, source.Database, new(), source.Lease,
                    new(source.Instance, source.Database, new())).OnCommitted(receipt);
                Assert.Equal(row, Assert.Single(reader.ReadPage(new(receipt.Facts.RunId, receipt.Facts.AttemptId, -1, 50)).Items));
                Assert.ThrowsAny<IOException>(() => reader.OpenOriginal(row.Key, row.ResultSha256));
                Assert.Equal(1, fixture.Base.Count("run_images"));
                using var connection = DatabaseConnections.Open(source.Database.DatabasePath, readOnly: true, allowPooling: true);
                using var transaction = connection.BeginTransaction(deferred: true);
                var published = Assert.IsType<RecordAsset>(NotificationReceiptAssets.ReadPublished(connection, transaction, receipt.Facts.RunId));
                Assert.Equal(row.ImageSha256, published.Sha256); Assert.Equal(row.SizeBytes, published.SizeBytes);
            }
            using (var opened = reader.OpenOriginal(row.Key, row.ResultSha256))
            using (var png = new MemoryStream())
            {
                opened.CopyTo(png);
                png.Position = 0;
                RgbCapturePng.Verify(png, row.Width!.Value, row.Height!.Value);
            }
            Assert.ThrowsAny<IOException>(() => reader.OpenOriginal(row.Key, new string('0', 64)));
            Assert.Equal(1, fixture.Base.Count("run_records"));
            Assert.Equal(original, new OperationStateStore(source.Instance, new()).Read(receipt.JournalId).Export());
            Assert.Equal(receipt, new AttemptReceiptStore(source.Database).Read(receipt.Facts.AttemptId));
        });
    }

    [Theory(DisplayName = "Run Image Metadata Survives A Failed History Transaction And Rejects An Unbound Capture")]
    [InlineData("rollback")]
    [InlineData("entry")]
    public async Task RevertsImageProjection(string fault)
    {
        var fixture = new PcStageFixture(hooks: false, nativeWindow: true);
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
            var source = fixture.Source;
            var query = new ImageCatalogQuery(receipt.Facts.RunId, receipt.Facts.AttemptId, -1, 50);
            var reader = new ImageCatalogReader(source.Instance, source.Database);
            var row = Assert.Single(reader.ReadPage(query).Items);
            if (fault == "entry")
            {
                fixture.Base.Execute($"UPDATE run_images SET capture_id='{Guid.NewGuid():D}' WHERE capture_id='{row.Key.CaptureId:D}';");
                Assert.ThrowsAny<IOException>(() => reader.ReadPage(query));
                Assert.ThrowsAny<IOException>(() => reader.OpenOriginal(row.Key, row.ResultSha256));
                return;
            }

            var records = new ExecutionRecordProjection(source.Instance, source.Database, new(), source.Lease,
                new(source.Instance, source.Database, new()));
            fixture.Base.Execute("CREATE TRIGGER fixture_image_history BEFORE INSERT ON history_runs " +
                "BEGIN SELECT RAISE(ABORT,'fixture_image_history'); END;");
            try
            {
                Assert.Throws<SqliteException>(() => records.OnCommitted(receipt));
                Assert.Equal(0, fixture.Base.Count("run_records"));
                Assert.Equal(row, Assert.Single(reader.ReadPage(query).Items));
            }
            finally { fixture.Base.Execute("DROP TRIGGER fixture_image_history;"); }
            records.OnCommitted(receipt);
            Assert.Equal(1, fixture.Base.Count("run_records"));
            Assert.Equal(row, Assert.Single(reader.ReadPage(query).Items));
            Assert.Equal(receipt, new AttemptReceiptStore(source.Database).Read(receipt.Facts.AttemptId));
        });
    }

    [Fact(DisplayName = "A Real Waiting Retry Keeps Its Old Attempt Image Header Without Inventing An Image Or Final Run Record")]
    public async Task KeepsRetryHeaders()
    {
        await using var fixture = await ProviderRuntimeFixture.CreateAsync("retry-interrupted",
            retrySafe: true, retryApproved: true, maximumAttempts: 2);
        var source = fixture.Source; var first = await fixture.RunInterruptedAsync();
        var records = new ExecutionRecordProjection(source.Instance, source.Database, new(), source.Lease,
            new(source.Instance, source.Database, new()));
        records.OnCommitted(first);
        var reader = new ImageCatalogReader(source.Instance, source.Database);
        Assert.Empty(reader.ReadPage(new(first.Facts.RunId, first.Facts.AttemptId, -1, 50)).Items);
        Assert.Equal(1, fixture.Base.Count("attempt_receipts")); Assert.Equal(0, fixture.Base.Count("run_records"));
        var retries = new ExecutionRetryService(source.Instance, source.Database, new(), source.Lease, fixture.Service, null, null, null, null);
        using var pending = Assert.IsType<PreparedExecutionRetry>(retries.Prepare(first.Facts.RunId, first.Facts.AttemptId, DateTimeOffset.UtcNow));
        _ = retries.Start(pending, DateTimeOffset.UtcNow);
        var second = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
        records.OnCommitted(second);
        Assert.Equal(first.Facts.RunId, second.Facts.RunId); Assert.NotEqual(first.Facts.AttemptId, second.Facts.AttemptId);
        Assert.Empty(reader.ReadPage(new(first.Facts.RunId, first.Facts.AttemptId, -1, 50)).Items);
        Assert.Empty(reader.ReadPage(new(second.Facts.RunId, second.Facts.AttemptId, -1, 50)).Items);
        Assert.Equal(2, fixture.Base.Count("attempt_receipts"));
        Assert.Equal(1, fixture.Base.Count("run_records"));
        Assert.Equal(first, new AttemptReceiptStore(source.Database).Read(first.Facts.AttemptId));
    }

    [Fact(DisplayName = "An Actual Window Png Reaches A Local Notification Only After The Final Record Producer Publishes Its Source Relation")]
    public async Task PublishesNotificationSources()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        var fixture = new PcStageFixture(accept: false, hooks: false, nativeWindow: true);
        await fixture.ExecuteAsync(async () =>
        {
            var source = fixture.Source; var task = Guid.NewGuid();
            var catalog = new NotificationCatalogService(source.Instance, source.Database, source.Lease,
                fixture.Base.Resources, fixture.Base.Index, new(), null);
            using var url = new SecretValue(new Uri(sink.Address, "hook").AbsoluteUri);
            var channel = NotificationChannelConfiguration.Default with { WebhookKind = NotificationWebhookKind.Generic,
                ScreenshotEnabled = true, WebhookTemplate = "{\"image\":{imageBase64},\"text\":{text}}" };
            await catalog.SaveAsync(Guid.NewGuid(), "local:image-catalog", 0, task, 0,
                new("actual captured image", "", NotificationTaskKind.Webhook, true, channel),
                [new(NotificationSecretField.WebhookUrl, 0, SecretDisposition.Set, url)], default);
            var definitions = source.Definitions.Read();
            var binding = definitions.Bindings.Single(value => value.Id == source.BindingA) with { NotifyEnabled = true, NotificationTaskIds = [task] };
            var changes = new AutomationChanges(definitions.Revision, [], [], [], [binding], [], [], []);
            source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), PcStageFixture.Subject, changes), changes, DateTimeOffset.UtcNow);
            _ = fixture.Base.Service.Start(Guid.NewGuid(), PcStageFixture.Subject,
                source.Request(new BindingTarget(source.BindingA)), DateTimeOffset.UtcNow);
            var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
            var finality = new ExecutionRunFinality(source.Instance, source.Database, new());
            new ExecutionRecordProjection(source.Instance, source.Database, new(), source.Lease, finality).OnCommitted(receipt);
            var image = Assert.Single(new ImageCatalogReader(source.Instance, source.Database)
                .ReadPage(new(receipt.Facts.RunId, receipt.Facts.AttemptId, -1, 50)).Items);
            new ExecutionNotificationRegistration(source.Instance, source.Database, new(), source.Lease, finality).OnCommitted(receipt);
            BlobReference sourceReference;
            using (var connection = DatabaseConnections.Open(source.Database.DatabasePath, readOnly: true, allowPooling: true))
            using (var transaction = connection.BeginTransaction(deferred: true))
            {
                sourceReference = Assert.IsType<BlobReference>(NotificationReceiptRows.Find(connection, transaction, receipt.Facts.AttemptId));
                var snapshot = new NotificationReceiptCodec(source.Instance, source.Database, new()).Read(sourceReference, connection, transaction);
                Assert.Equal(image.ImageSha256, snapshot.Document.Screenshot!.Sha256);
                Assert.Equal(image.SizeBytes, snapshot.Document.Screenshot.SizeBytes);
                transaction.Commit();
            }
            var delivery = new NotificationDeliveryService(source.Instance, source.Database, new(), source.Lease);
            Assert.Equal(1, delivery.MaterializePending(64));
            await using var sender = new NotificationSender(source.Instance, source.Database, new(), source.Lease,
                new(source.Instance, source.Database, source.Lease, fixture.Base.Resources, fixture.Base.Index, new()),
                NotificationWebhookEndpoints.LocalSink(sink.Address), null);
            var reference = Assert.Single(sender.ReadQueuedForSource(sourceReference, default, 4));
            var saved = new NotificationDeliveryCodec(source.Instance).Read(reference);
            using var root = fixture.Base.Resources.TryAcquire(saved.Document.OperationId, NotificationSender.Claims).Lease;
            Assert.NotNull(root);
            Assert.Equal(NotificationDeliveryState.Succeeded, await sender.SendOwnedAsync(root, fixture.Base.Resources, reference, default, null));
            var request = Assert.Single(sink.Requests);
            var indexed = Assert.Single(RunImageIndex.Read(source.Instance, receipt.Facts.RunId, receipt.Facts.AttemptId));
            var bytes = File.ReadAllBytes(RunImageIndex.PathFor(source.Instance, indexed.RelativePath!));
            var base64 = Convert.ToBase64String(bytes);
            Assert.InRange(request.BodyBytes, 1, 65536);
            using var packet = JsonDocument.Parse(request.Prefix);
            Assert.Equal(base64, packet.RootElement.GetProperty("image").GetString());
            Assert.Equal(receipt, new AttemptReceiptStore(source.Database).Read(receipt.Facts.AttemptId));
        });
    }
}
