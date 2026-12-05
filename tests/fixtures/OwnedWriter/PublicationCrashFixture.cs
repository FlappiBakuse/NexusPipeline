using NexusPipeline.Platform.Maintenance;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage.Sqlite;

internal static class PublicationCrashFixture
{
    internal static int Run(string[] args)
    {
        if (args is not [var root, var mode, var report] || mode is not ("candidate-written" or "published" or "final-sql")) return 2;
        OwnedFixtureEvidence.RequirePath(root); OwnedFixtureEvidence.RequirePath(report);
        try
        {
            var instance = new InstanceRoot(new()).OpenOrCreate(Path.Combine(root, "runtime"));
            var database = NexusStateDatabase.CreateFresh(instance, null);
            using var lease = InstanceLease.Acquire(instance, new());
            var index = new StartupJournalRecovery(instance, new(), database,
                new(Path.Combine(root, "host"), Path.Combine(instance.RuntimeRoot, "extensions")), null).Recover(lease);
            var resources = new ResourceLeaseManager(new HostLifecycle(index, TimeProvider.System));
            var operationId = Guid.NewGuid(); var taskId = Guid.NewGuid();
            var observer = new Observer(instance, operationId, taskId, mode, report);
            var service = new NotificationCatalogService(instance, database, lease, resources, index, new(), observer);
            if (mode == "final-sql")
            {
                using var connection = DatabaseConnections.Open(database.DatabasePath, false, true);
                using var command = connection.CreateCommand();
                command.CommandText = $"""
                    CREATE TRIGGER main.notification_final_fault BEFORE INSERT ON operation_deduplication
                    WHEN NEW.operation_id='{operationId:D}' BEGIN SELECT RAISE(ABORT,'notification_final_fault'); END;
                    """;
                command.ExecuteNonQuery();
            }
            using var url = new SecretValue("https://notification-fixture.invalid/owner");
            using var secret = new SecretValue("notification-owned-creator-secret");
            try
            {
                service.SaveAsync(operationId, "local:notification-owner-fixture", 0, taskId, 0,
                    new("owner-task", "", NotificationTaskKind.Webhook, true, NotificationChannelConfiguration.Default),
                    [new(NotificationSecretField.WebhookUrl, 0, SecretDisposition.Set, url),
                     new(NotificationSecretField.WebhookSecret, 0, SecretDisposition.Set, secret)], default).GetAwaiter().GetResult();
            }
            catch (SqliteException) when (mode == "final-sql")
            {
                using (var connection = DatabaseConnections.Open(database.DatabasePath, false, true))
                using (var command = DatabaseConnections.Command(connection, null, "DROP TRIGGER main.notification_final_fault;"))
                    command.ExecuteNonQuery();
                observer.Pause();
            }
            return 1;
        }
        catch (Exception error)
        {
            if (!File.Exists(report)) OwnedFixtureEvidence.WriteReport(report, new { status = "refused", code = error.Message, errorType = error.GetType().FullName });
            return 1;
        }
    }

    private sealed class Observer(RuntimeInstance instance, Guid operationId, Guid taskId,
        string mode, string report) : ISecretPreparationObserver
    {
        public void Reached(SecretPreparationPoint point, Guid journalId)
        {
            if (mode == "candidate-written" && point == SecretPreparationPoint.CiphertextFlushed ||
                mode == "published" && point == SecretPreparationPoint.Published) Pause();
        }

        internal void Pause()
        {
            OwnedFixtureEvidence.WriteReport(report, new { status = "faultReady", mode, instance, operationId, taskId,
                processId = Environment.ProcessId });
            Thread.Sleep(Timeout.Infinite);
        }
    }
}
