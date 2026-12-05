using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class SecretCrashTests
{
    [Theory]
    [InlineData(SecretPreparationPoint.CiphertextFlushed, false)]
    [InlineData(SecretPreparationPoint.Published, true)]
    public async Task PreservesPublicationIdentityAcrossCreatorTermination(SecretPreparationPoint point, bool published)
    {
        const string synthetic = "secret-crash-owned-fixture";
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "secret-crash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var reportPath = Path.Combine(root, "fault.json");
        using var owner = new OwnedCrashProcess();
        var identity = owner.Start(["secret-preparation", root, point.ToString(), reportPath], root, Guid.NewGuid(), Guid.NewGuid(), Path.Combine(root, "process.json"));
        var report = await OwnedCrashProcess.ReadReportAsync(reportPath);
        Assert.Equal("faultReady", report.GetProperty("status").GetString());
        Assert.Equal(identity.ProcessId, report.GetProperty("processId").GetInt32());
        Assert.True((await owner.StopAsync()).CompleteJobStopped);
        _ = await owner.AwaitExitAsync();

        var instance = report.GetProperty("instance").Deserialize<RuntimeInstance>()!;
        var key = report.GetProperty("key").Deserialize<SecretFieldKey>()!;
        var operationId = report.GetProperty("operationId").GetGuid();
        using var lease = InstanceLease.Acquire(instance, new());
        var roots = new PayloadApplyRoots(Path.Combine(root, "host"), Path.Combine(instance.RuntimeRoot, "extensions"));
        var database = NexusStateDatabase.OpenExisting(instance, Path.Combine(root, "startup"), new JournalStartupAdmission(instance, new(), roots, null, null), null);
        var index = new StartupJournalRecovery(instance, new(), database, roots, null).Recover(lease);
        Assert.True(index.Current.IsReady);
        var store = new SecretFieldStore(instance, database, null);
        using var value = new SecretValue(synthetic);
        var original = await store.GetStateAsync(key, default);
        Assert.Equal(published, original.IsConfigured);
        Assert.Equal(published, store.Lookup(operationId, key, 0, SecretDisposition.Set, value, default) is not null);
        var result = await store.ApplyAsync(operationId, key, 0, SecretDisposition.Set, value, default);
        Assert.Equal(1, result.Revision);
        if (published) Assert.Equal(original, result);
        var atomic = await store.ReadVersionedAsync(key, default);
        using var content = Assert.IsType<SecretValue>(atomic.Content);
        Assert.Equal(result.SecretId, atomic.SecretId);
        Assert.Equal(result.Revision, atomic.Revision);
        content.Use(chars => Assert.True(chars.SequenceEqual(synthetic)));
        Assert.DoesNotContain(new OperationRecoveryStore(database).ReadSnapshot().Journals, journal => journal.OperationId == operationId);
    }
}
