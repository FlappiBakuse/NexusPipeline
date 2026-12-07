using System.Runtime.Versioning;
using System.Security.Cryptography;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Notifications;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
internal sealed class NotificationExecutionFixture : IAsyncDisposable
{
    private readonly ExecutionSequentialFixture _fixture = new(accept: false);
    internal PlanBuilderFixture Source => _fixture.Source;
    internal ExecutionAdmissionFixture Base => _fixture.Base;
    internal AttemptReceipt Receipt { get; private set; } = null!;
    internal Guid TaskId { get; } = Guid.NewGuid();
    internal NotificationRuntime Runtime { get; }

    internal NotificationExecutionFixture(Uri address)
    {
        Runtime = new(Source.Instance, Source.Database, new(), Source.Lease, Base.Resources,
            new(Source.Instance, Source.Database, Source.Lease, Base.Resources, Base.Index, new()),
            NotificationWebhookEndpoints.LocalSink(address), TimeProvider.System);
    }

    internal async Task Execute(NotificationTaskInput input, IReadOnlyList<NotificationSecretEdit> edits, byte[]? png = null)
    {
        var tasks = new NotificationCatalogService(Source.Instance, Source.Database, Source.Lease, Base.Resources, null);
        await tasks.SaveAsync(Guid.NewGuid(), "notification-fixture", 0, TaskId, 0, input, edits, default);
        var catalog = Source.Definitions.Read();
        var binding = catalog.Bindings.Single(item => item.Id == Source.OtherBinding);
        var changes = new AutomationChanges(catalog.Revision, [], [], [],
            [binding with { NotifyEnabled = true, NotificationTaskIds = [TaskId] }], [], [], []);
        Source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), ExecutionSequentialFixture.Subject, changes), changes, DateTimeOffset.UtcNow);
        var consumer = new ExecutionRuntimeConsumer(Source.Instance, Source.Database, new(), Source.Lease,
            Base.Resources, Base.Index, Base.Inbox, null, null, null);
        Base.Service.Start(Guid.NewGuid(), ExecutionSequentialFixture.Subject, Source.Request(new BindingTarget(Source.OtherBinding)), DateTimeOffset.UtcNow);
        Receipt = Assert.IsType<AttemptReceipt>(await consumer.RunNextAsync(default));
        if (png is null) Runtime.OnCommitted(Receipt);
        else
        {
            new ExecutionRecordProjection(Source.Instance, Source.Database, new(), Source.Lease,
                new(Source.Instance, Source.Database, new())).OnCommitted(Receipt);
            IndexImage(png);
            Assert.True(Runtime.EnqueueRun(Receipt));
        }
    }

    private void IndexImage(byte[] png)
    {
        var facts = Receipt.Facts;
        var relative = FormattableString.Invariant($"data/screenshots/{DateTimeOffset.UtcNow:yyyy-MM-dd}/{facts.RunId:N}/fixture.png");
        var path = RunImageIndex.PathFor(Source.Instance, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, png);
        var image = new ImageCatalogItem(0, new(facts.RunId, facts.AttemptId, "fixture", Guid.NewGuid()),
            RunImageOutcome.Captured, "fixture_capture", 1, 1, Receipt.PlanDigest, null, Receipt.SourceReceiptDigest,
            Convert.ToHexStringLower(SHA256.HashData(png)), png.LongLength);
        Source.Database.Write((connection, transaction) =>
        {
            RunImageIndex.Index(connection, transaction, new(image, relative));
            return true;
        }, false);
    }

    public async ValueTask DisposeAsync()
    {
        await Runtime.DisposeAsync();
        _fixture.Dispose();
    }
}
