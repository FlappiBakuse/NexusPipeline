using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage.Sqlite;

internal static class SecretCrashFixture
{
    internal static int Run(string[] args)
    {
        if (args is not [var root, var pointValue, var report] || !Enum.TryParse<SecretPreparationPoint>(pointValue, out var target)) return 2;
        OwnedFixtureEvidence.RequirePath(root); OwnedFixtureEvidence.RequirePath(report);
        try
        {
            var instance = new InstanceRoot(new()).OpenOrCreate(Path.Combine(root, "runtime"));
            var database = NexusStateDatabase.CreateFresh(instance, null);
            using var lease = InstanceLease.Acquire(instance, new());
            var recovery = new StartupJournalRecovery(instance, new(), database,
                new(Path.Combine(root, "host"), Path.Combine(instance.RuntimeRoot, "extensions")), null).Recover(lease);
            var resources = new ResourceLeaseManager(new HostLifecycle(recovery, TimeProvider.System));
            var operation = Guid.NewGuid(); var key = new SecretFieldKey("fixture-extension", Guid.NewGuid(), "credential");
            using var mutation = resources.TryAcquire(operation, [new("secrets:fields", ResourceClaimMode.Mutation)]).Lease
                ?? throw new IOException("fixture_secret_admission_failed");
            using var value = new SecretValue("secret-crash-owned-fixture");
            var store = new SecretFieldStore(instance, database, new Observer(instance, key, target, report));
            store.ApplyAsync(operation, key, 0, SecretDisposition.Set, value, default).GetAwaiter().GetResult();
            return 1;
        }
        catch (Exception error)
        {
            if (!File.Exists(report)) OwnedFixtureEvidence.WriteReport(report, new { status = "refused", code = error.Message, errorType = error.GetType().FullName });
            return 1;
        }
    }

    private sealed class Observer(RuntimeInstance instance, SecretFieldKey key, SecretPreparationPoint target, string report) : ISecretPreparationObserver
    {
        public void Reached(SecretPreparationPoint point, Guid operationId)
        {
            if (point != target) return;
            OwnedFixtureEvidence.WriteReport(report, new { status = "faultReady", point = point.ToString(), operationId,
                processId = Environment.ProcessId, instance, key });
            Thread.Sleep(Timeout.Infinite);
        }
    }
}
