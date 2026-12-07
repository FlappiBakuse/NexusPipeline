using System.Runtime.Versioning;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Notifications;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
internal sealed class SavedTaskFixture : IAsyncDisposable
{
    internal ExecutionAdmissionFixture Base { get; } = new();
    internal NotificationCatalogService Catalog { get; }
    internal NotificationRuntime Runtime { get; }
    internal Guid TaskId { get; } = Guid.NewGuid();

    internal SavedTaskFixture(TimeProvider? clock = null)
    {
        var source = Base.Source;
        Catalog = new(source.Instance, source.Database, source.Lease, Base.Resources, null);
        Runtime = new(source.Instance, source.Database, new(), source.Lease, Base.Resources,
            new(source.Instance, source.Database, source.Lease, Base.Resources, Base.Index, new()),
            NotificationWebhookEndpoints.Production, clock ?? TimeProvider.System);
        Runtime.InitializeStartup();
    }

    internal async Task Save(Uri sink, bool enabled = true)
    {
        var input = new NotificationTaskInput("saved only", "", NotificationTaskKind.Webhook, enabled,
            NotificationChannelConfiguration.Default with
            {
                WebhookKind = NotificationWebhookKind.Generic, WebhookTemplate = "{\"text\":{text}}"
            });
        using var url = new SecretValue(sink.AbsoluteUri);
        await Catalog.SaveAsync(Guid.NewGuid(), "local:saved-test", 0, TaskId, 0, input,
            [new(NotificationSecretField.WebhookUrl, 0, SecretDisposition.Set, url)], default);
    }

    public async ValueTask DisposeAsync()
    {
        await Runtime.DisposeAsync();
        Base.Dispose();
    }
}
