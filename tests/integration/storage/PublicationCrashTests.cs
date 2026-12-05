using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Security;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class PublicationCrashTests
{
    [Theory]
    [InlineData("candidate-written", false)]
    [InlineData("final-sql", false)]
    [InlineData("published", true)]
    public async Task ReopensConsistentTasksAndCredentials(string mode, bool committed)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "notification-owner-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var reportPath = Path.Combine(root, "fault.json");
        using var owner = new OwnedCrashProcess();
        var identity = owner.Start(["notification-publication-recovery", root, mode, reportPath], root,
            Guid.NewGuid(), Guid.NewGuid(), Path.Combine(root, "process.json"));
        var report = await OwnedCrashProcess.ReadReportAsync(reportPath);
        Assert.Equal("faultReady", report.GetProperty("status").GetString());
        Assert.Equal(identity.ProcessId, report.GetProperty("processId").GetInt32());
        Assert.True((await owner.StopAsync()).CompleteJobStopped);
        _ = await owner.AwaitExitAsync();

        var instance = report.GetProperty("instance").Deserialize<RuntimeInstance>()!;
        var operation = report.GetProperty("operationId").GetGuid();
        var taskId = report.GetProperty("taskId").GetGuid();
        using var lease = InstanceLease.Acquire(instance, new());
        var roots = new PayloadApplyRoots(Path.Combine(root, "host"), Path.Combine(instance.RuntimeRoot, "extensions"));
        var database = NexusStateDatabase.OpenExisting(instance, Path.Combine(root, "startup"), new JournalStartupAdmission(instance, new(), roots, null, null), null);
        var index = new StartupJournalRecovery(instance, new(), database, roots, null).Recover(lease);
        Assert.True(index.Current.IsReady);
        var service = new NotificationCatalogService(instance, database, lease,
            new(new HostLifecycle(index, TimeProvider.System)), index, new(), null);
        Assert.Equal(committed ? 1 : 0, service.Read().Revision);

        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
        {
            foreach (var field in new[] { NotificationSecretField.WebhookUrl, NotificationSecretField.WebhookSecret })
            {
                var key = SecretFieldKey.NotificationTask(instance.InstanceId, taskId, field);
                var saved = SecretFieldRows.ReadField(connection, null, key);
                Assert.Equal(committed, saved.SecretId is not null);
                Assert.Equal(committed ? 1 : 0, saved.Revision);
            }
            using var journals = DatabaseConnections.Command(connection, null, "SELECT count(*) FROM main.operation_journals WHERE operation_kind='secretPrepare';");
            Assert.Equal(0L, journals.ExecuteScalar());
        }

        using var url = new SecretValue("https://notification-fixture.invalid/owner");
        using var secret = new SecretValue("notification-owned-creator-secret");
        var result = await service.SaveAsync(operation, "local:notification-owner-fixture", 0, taskId, 0,
            new("owner-task", "", NotificationTaskKind.Webhook, true, NotificationChannelConfiguration.Default),
            [new(NotificationSecretField.WebhookUrl, 0, SecretDisposition.Set, url), new(NotificationSecretField.WebhookSecret, 0, SecretDisposition.Set, secret)], default);
        Assert.Equal(1, result.Revision);
        Assert.Equal(taskId, Assert.Single(result.Tasks).Id);
        Assert.Equal(1, service.Read().Revision);
    }
}
