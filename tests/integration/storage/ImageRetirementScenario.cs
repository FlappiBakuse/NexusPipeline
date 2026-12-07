using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Records;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
internal sealed class ImageRetirementScenario(PcStageFixture fixture, AttemptReceipt receipt)
{
    internal PcStageFixture Fixture => fixture;
    internal PlanBuilderFixture Source => fixture.Source;
    internal AttemptReceipt Receipt => receipt;
    internal ImageCatalogReader Images => new(Source.Instance, Source.Database);
    internal RunRetentionService Service => new(Source.Instance, Source.Database, new(),
        Source.Lease, fixture.Base.Resources, fixture.Base.Index);
    internal ImageCatalogItem Image => Assert.Single(Images.ReadPage(new(receipt.Facts.RunId, receipt.Facts.AttemptId, -1, 50)).Items);
    internal string PngPath => Path.Combine(Source.Instance.RuntimeRoot, "blobs", "content", Image.ImageSha256 + ".bin");

    internal static async Task RunAsync(Func<ImageRetirementScenario, Task> action, Uri? notification = null)
    {
        var fixture = new PcStageFixture(accept: notification is null, hooks: false, nativeWindow: true);
        await fixture.ExecuteAsync(async () =>
        {
            if (notification is not null) await PrepareNotification(fixture, notification);
            var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
            new ExecutionRecordProjection(fixture.Source.Instance, fixture.Source.Database, new(), fixture.Source.Lease,
                new(fixture.Source.Instance, fixture.Source.Database, new())).OnCommitted(receipt);
            var observed = new JournalWriterStore(fixture.Source.Database).ObserveForCurrentExecutor(receipt.JournalId, null);
            Assert.True(observed.IsComplete); Assert.Equal(WriterState.Stopped, observed.State);
            await action(new(fixture, receipt));
        });
    }

    private static async Task PrepareNotification(PcStageFixture fixture, Uri sink)
    {
        var source = fixture.Source; var task = Guid.NewGuid();
        var catalog = new NotificationCatalogService(source.Instance, source.Database, source.Lease,
            fixture.Base.Resources, fixture.Base.Index, new(), null);
        using var url = new SecretValue(sink.AbsoluteUri);
        await catalog.SaveAsync(Guid.NewGuid(), "local:image-retirement", 0, task, 0,
            new("image retirement", "", NotificationTaskKind.Webhook, true, NotificationChannelConfiguration.Default with {
                WebhookKind = NotificationWebhookKind.Generic, ScreenshotEnabled = true,
                WebhookTemplate = "{\"image\":{imageBase64}}", TimeoutSeconds = 120 }),
            [new(NotificationSecretField.WebhookUrl, 0, SecretDisposition.Set, url)], default);
        var definitions = source.Definitions.Read();
        var binding = definitions.Bindings.Single(value => value.Id == source.BindingA) with { NotifyEnabled = true, NotificationTaskIds = [task] };
        var changes = new AutomationChanges(definitions.Revision, [], [], [], [binding], [], [], []);
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), PcStageFixture.Subject, changes),
            changes, DateTimeOffset.UtcNow);
        _ = fixture.Base.Service.Start(Guid.NewGuid(), PcStageFixture.Subject,
            source.Request(new BindingTarget(source.BindingA)), DateTimeOffset.UtcNow);
    }

    internal void RequireOriginal(byte[] journal, ImageCatalogItem image)
    {
        Assert.Equal(journal, new OperationStateStore(Source.Instance, new()).Read(receipt.JournalId).Export());
        Assert.Equal(receipt, new AttemptReceiptStore(Source.Database).Read(receipt.Facts.AttemptId));
        Assert.Equal(1, fixture.Base.Count("execution_image_asset_catalog"));
        Assert.Contains(new RecordAssetStore(Source.Database, new(Source.Instance, new())).ReadForRun(receipt.Facts.RunId, null, 50).Items,
            asset => asset.Kind == RecordAssetKind.Screenshot && asset.Sha256 == image.ImageSha256);
    }
}
