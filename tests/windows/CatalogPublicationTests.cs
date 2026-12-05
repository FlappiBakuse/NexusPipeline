using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.WindowsTests;

public sealed class CatalogPublicationTests
{
    [Theory]
    [InlineData(NotificationSecretField.WebhookUrl)]
    [InlineData(NotificationSecretField.SmtpPassword)]
    [InlineData(null)]
    public async Task RollsBackCatalogAndFieldReceiptsOnCommitFault(NotificationSecretField? field)
    {
        using var runtime = SecretTestRuntime.Create();
        var service = new NotificationCatalogService(runtime.Instance, runtime.Database, runtime.Lease, runtime.Resources, runtime.Index, new(), null);
        var task = Guid.NewGuid();
        var operation = Guid.NewGuid();
        var faultOperation = field is { } child ? NotificationPublicationCodec.ChildOperation(operation, child) : operation;
        using var connection = DatabaseConnections.Open(runtime.Database.DatabasePath, false, true);
        using var trigger = connection.CreateCommand();
        trigger.CommandText = $"""
            CREATE TRIGGER main.notification_fault BEFORE INSERT ON operation_deduplication
            WHEN NEW.operation_id='{faultOperation:D}' BEGIN SELECT RAISE(ABORT,'notification_fault'); END;
            """;
        trigger.ExecuteNonQuery();
        using var endpoint = new SecretValue("https://notification-fixture.invalid/test");
        var input = new NotificationTaskInput("task", "", NotificationTaskKind.Webhook, true, NotificationChannelConfiguration.Default);
        ValueTask<NotificationTaskCatalog> Save() => service.SaveAsync(operation, "local:fixture", 0, task, 0, input,
            [new(NotificationSecretField.WebhookUrl, 0, SecretDisposition.Set, endpoint)], default);
        await Assert.ThrowsAsync<SqliteException>(async () => await Save());
        Assert.Equal(0, service.Read().Revision);
        Assert.False((await runtime.Store.GetStateAsync(SecretFieldKey.NotificationTask(runtime.Instance.InstanceId, task,
            NotificationSecretField.WebhookUrl), default)).IsConfigured);
        Assert.Null(NotificationCatalogRows.ReadReceipt(connection, null, operation));
        trigger.CommandText = "DROP TRIGGER main.notification_fault;";
        trigger.ExecuteNonQuery();
        Assert.Equal(1, (await Save()).Revision);
        Assert.Equal(1, (await Save()).Revision);
    }

    [Fact(DisplayName = "Ninety Nine Maximum Templates Use Separate Immutable Task Definitions Within The Metadata Limit")]
    public void BoundsMaximumTemplates()
    {
        using var runtime = SecretTestRuntime.Create();
        var configuration = NotificationChannelConfiguration.Default with { WebhookTemplate = new string('x', 65536) };
        var catalog = new NotificationTaskCatalog(99, 99, Enumerable.Range(0, 99).Select(index =>
            new NotificationTaskDefinition(Guid.NewGuid(), 1, $"task-{index}", "", NotificationTaskKind.Webhook, true, configuration))
            .ToImmutableArray());
        var codec = new NotificationCatalogCodec(runtime.Instance);
        var snapshot = codec.Read(codec.Persist(catalog).Reference);
        Assert.True(snapshot.Reference.SizeBytes < StrictJson.MaximumBytes);
        Assert.All(snapshot.Document.Tasks, entry => Assert.True(entry.Definition.SizeBytes < StrictJson.MaximumBytes));
        Assert.True(snapshot.Document.Tasks.Sum(entry => entry.Definition.SizeBytes) > StrictJson.MaximumBytes);
        Assert.Equal(catalog.Revision, snapshot.Catalog.Revision);
        Assert.Equal(catalog.MaximumTasks, snapshot.Catalog.MaximumTasks);
        Assert.Equal(catalog.Tasks.ToArray(), snapshot.Catalog.Tasks.ToArray());
        Assert.Equal(99, snapshot.Catalog.Tasks.Length);
        Assert.All(snapshot.Catalog.Tasks, task => Assert.Equal(configuration, task.Configuration));
    }

    [Theory(DisplayName = "Saved Catalog Metadata Does Not Accept Unknown Or Missing Members")]
    [InlineData("unknown")]
    [InlineData("missing")]
    public void RejectsUnknownMetadata(string damage)
    {
        using var runtime = SecretTestRuntime.Create();
        var codec = new NotificationCatalogCodec(runtime.Instance);
        var text = Encoding.UTF8.GetString(NotificationCatalogCodec.Encode(NotificationCatalogCodec.Describe(runtime.Instance.InstanceId, NotificationTaskCatalog.Empty).Document));
        text = damage == "unknown" ? text.Replace("{", "{\"unknown\":0,", StringComparison.Ordinal)
            : text.Replace("\"maximumTasks\":10,", "", StringComparison.Ordinal);
        var bytes = Encoding.UTF8.GetBytes(text);
        var reference = codec.PersistPlan(bytes);
        Assert.Throws<JsonException>(() => codec.Read(reference));
    }
}
