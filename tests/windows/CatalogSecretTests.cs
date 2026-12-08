using System.Runtime.Versioning;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.WindowsTests;

[SupportedOSPlatform("windows")]
public sealed class CatalogSecretTests
{
    [Fact(DisplayName = "Actual Dpapi Fields Follow Catalog Replacement Clear And Original Operation Replay Without Reusing A Deleted Task Id")]
    public async Task PreservesCredentialReplay()
    {
        using var runtime = SecretTestRuntime.Create();
        var service = Service(runtime);
        var taskId = Guid.NewGuid(); var originalOperation = Guid.NewGuid();
        using var url = new SecretValue("https://notification-fixture.invalid/original");
        using var secret = new SecretValue("notification-original-signing-secret");
        var input = new NotificationTaskInput("original", "", NotificationTaskKind.Webhook, true, NotificationChannelConfiguration.Default);
        var original = await service.SaveAsync(originalOperation, "local:notification-fixture", 0, taskId, 0, input,
            [new(NotificationSecretField.WebhookUrl, 0, SecretDisposition.Set, url), new(NotificationSecretField.WebhookSecret, 0, SecretDisposition.Set, secret)], default);
        var oldUrl = await Status(runtime, taskId, NotificationSecretField.WebhookUrl);
        var oldSecret = await Status(runtime, taskId, NotificationSecretField.WebhookSecret);
        Assert.True(oldUrl.IsReadable); Assert.True(oldSecret.IsReadable);
        AssertMaterial(runtime, taskId, NotificationSecretField.WebhookUrl, oldUrl.SecretId!.Value, "https://notification-fixture.invalid/original");
        AssertMaterial(runtime, taskId, NotificationSecretField.WebhookSecret, oldSecret.SecretId!.Value, "notification-original-signing-secret");
        using var replacement = new SecretValue("https://notification-fixture.invalid/replacement");
        var next = await service.SaveAsync(Guid.NewGuid(), "local:notification-fixture", 1, taskId, 1, input with { Name = "replacement" },
            [new(NotificationSecretField.WebhookUrl, 1, SecretDisposition.Set, replacement),
             new(NotificationSecretField.WebhookSecret, 1, SecretDisposition.Clear, null)], default);
        Assert.Equal(2, next.Revision);
        var replaced = await Status(runtime, taskId, NotificationSecretField.WebhookUrl);
        Assert.Equal(2, replaced.Revision); Assert.NotEqual(oldUrl.SecretId, replaced.SecretId);
        Assert.False((await Status(runtime, taskId, NotificationSecretField.WebhookSecret)).IsConfigured);
        AssertMaterial(runtime, taskId, NotificationSecretField.WebhookUrl, replaced.SecretId!.Value, "https://notification-fixture.invalid/replacement");
        var replay = await service.SaveAsync(originalOperation, "local:notification-fixture", 0, taskId, 0, input,
            [new(NotificationSecretField.WebhookUrl, 0, SecretDisposition.Set, url), new(NotificationSecretField.WebhookSecret, 0, SecretDisposition.Set, secret)], default);
        Assert.Equal(original.Revision, replay.Revision);
        Assert.Equal(original.Tasks.ToArray(), replay.Tasks.ToArray());
        Assert.Equal(replaced, await Status(runtime, taskId, NotificationSecretField.WebhookUrl));
        var deleted = await service.DeleteAsync(Guid.NewGuid(), "local:notification-fixture", 2, taskId, 2, default);
        Assert.Empty(deleted.Tasks);
        var rejectedOperation = Guid.NewGuid();
        var error = await Assert.ThrowsAsync<IOException>(async () =>
            await service.SaveAsync(rejectedOperation, "local:notification-fixture", 3, taskId, 0, input, [], default));
        Assert.Equal("notification_task_id_retired", error.Message);
        using var connection = DatabaseConnections.Open(runtime.Database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand(); command.CommandText = "SELECT 1 FROM main.operations WHERE operation_id=$id;";
        command.Parameters.AddWithValue("$id", rejectedOperation.ToString("D"));
        Assert.Null(command.ExecuteScalar());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColdStartupResolvesNotificationPublicationBySqliteReceipt(bool committed)
    {
        var taskId = Guid.NewGuid();
        var operation = Guid.NewGuid();
        var input = new NotificationTaskInput("original", "", NotificationTaskKind.Webhook, true, NotificationChannelConfiguration.Default);
        const string subject = "local:notification-fixture";
        RuntimeInstance instance;
        byte[] expectedBytes;
        Guid? expectedSecret;
        using (var runtime = SecretTestRuntime.Create())
        {
            instance = runtime.Instance;
            var service = Service(runtime);
            using var original = new SecretValue("https://notification-fixture.invalid/original");
            using var replacement = new SecretValue("https://notification-fixture.invalid/replacement");
            await service.SaveAsync(Guid.NewGuid(), subject, 0, taskId, 0, input,
                [new(NotificationSecretField.WebhookUrl, 0, SecretDisposition.Set, original)], default);
            var documentPath = Path.Combine(new RuntimeLayout(instance).Config, NotificationConfigDocument.FileName);
            var before = File.ReadAllBytes(documentPath);
            var publication = new NotificationConfigPublication(instance);
            if (committed)
            {
                await service.SaveAsync(operation, subject, 1, taskId, 1, input with { Name = "replacement" },
                    [new(NotificationSecretField.WebhookUrl, 1, SecretDisposition.Set, replacement)], default);
                var after = File.ReadAllBytes(documentPath);
                publication.Prepare(operation, before, after);
                publication.Publish(before);
                expectedBytes = after;
            }
            else
            {
                var current = NotificationConfigDocument.Read(instance);
                var channel = Assert.Single(current.Channels) with
                {
                    Secrets = new Dictionary<string, Guid> { [NotificationSecretFields.Name(NotificationSecretField.WebhookUrl)] = Guid.NewGuid() }
                };
                var unpublished = current with
                {
                    PublicationId = operation,
                    Revision = 2,
                    Tasks = [Assert.Single(current.Tasks) with { Revision = 2, Name = "replacement" }],
                    Channels = [channel]
                };
                var after = RuntimeDocumentFile.Encode(unpublished);
                publication.Prepare(operation, before, after);
                publication.Publish(after);
                Assert.Equal(after, File.ReadAllBytes(documentPath));
                expectedBytes = before;
            }
            expectedSecret = (await Status(runtime, taskId, NotificationSecretField.WebhookUrl)).SecretId;
        }

        using var lease = InstanceLease.Acquire(instance, new ContractReader());
        var database = RuntimeStorage.Initialize(instance, lease);
        var actual = File.ReadAllBytes(Path.Combine(new RuntimeLayout(instance).Config, NotificationConfigDocument.FileName));
        Assert.Equal(expectedBytes, actual);
        var index = RuntimeOperationRecovery.Recover(instance, new(), database, lease,
            new(Path.Combine(instance.RuntimeRoot, "host"), Path.Combine(instance.RuntimeRoot, "extensions")));
        var lifecycle = new HostLifecycle(index, TimeProvider.System);
        var serviceAfterRestart = new NotificationCatalogService(instance, database, lease,
            new ResourceLeaseManager(lifecycle), null);
        var state = serviceAfterRestart.Read();
        Assert.Equal(committed ? 2 : 1, state.Revision);
        Assert.Equal(expectedSecret, NotificationConfigDocument.Read(instance).SecretId(taskId, NotificationSecretField.WebhookUrl));
        using var edited = new SecretValue("https://notification-fixture.invalid/edited");
        var revision = state.Revision;
        var next = await serviceAfterRestart.SaveAsync(Guid.NewGuid(), subject, revision, taskId, revision,
            input with { Name = "edited" }, [new(NotificationSecretField.WebhookUrl, revision, SecretDisposition.Set, edited)], default);
        Assert.Equal("edited", Assert.Single(next.Tasks).Name);
    }

    private static NotificationCatalogService Service(SecretTestRuntime runtime) =>
        new(runtime.Instance, runtime.Database, runtime.Lease, runtime.Resources, null);

    private static ValueTask<SecretFieldStatus> Status(SecretTestRuntime runtime, Guid taskId, NotificationSecretField field) =>
        runtime.Store.GetStateAsync(SecretFieldKey.NotificationTask(runtime.Instance.InstanceId, taskId, field), default);

    private static void AssertMaterial(SecretTestRuntime runtime, Guid taskId, NotificationSecretField field, Guid secretId, string expected)
    {
        using var material = runtime.Store.ReadNotificationSnapshot(taskId, field, secretId);
        material.Use(chars => Assert.True(chars.SequenceEqual(expected)));
    }
}
