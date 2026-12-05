using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Extensions;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class DocumentCrashTests
{
    [Theory]
    [InlineData(SecretPreparationPoint.CiphertextFlushed, false)]
    [InlineData(SecretPreparationPoint.Published, true)]
    public async Task ReopensTheWholeCommitOrThePreviousDocument(SecretPreparationPoint point, bool committed)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "secret-document-crash-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var reportPath = Path.Combine(root, "fault.json");
        using var owner = new OwnedCrashProcess();
        _ = owner.Start(["secret-document", root, point.ToString(), reportPath], root, Guid.NewGuid(), Guid.NewGuid(), Path.Combine(root, "native.json"));
        var report = await OwnedCrashProcess.ReadReportAsync(reportPath);
        Assert.Equal("faultReady", report.GetProperty("status").GetString());
        var instance = report.GetProperty("instance").Deserialize<RuntimeInstance>()!;
        var subject = report.GetProperty("subjectId").GetGuid();
        var operation = report.GetProperty("operationId").GetGuid();
        Assert.True((await owner.StopAsync()).CompleteJobStopped);
        _ = await owner.AwaitExitAsync();

        using var lease = InstanceLease.Acquire(instance, new());
        var roots = new PayloadApplyRoots(Path.Combine(root, "host"), Path.Combine(instance.RuntimeRoot, "extensions"));
        var database = NexusStateDatabase.OpenExisting(instance, Path.Combine(root, "startup"), new JournalStartupAdmission(instance, new(), roots, null, null), null);
        var index = new StartupJournalRecovery(instance, new(), database, roots, null).Recover(lease);
        Assert.True(index.Current.IsReady);
        var service = new SecretDocumentService(instance, database, lease, new(new(index, TimeProvider.System)), index, new(), null, null);
        var receipt = service.ReadCommit(operation, "fixture-plugin", "fixture:editor");
        Assert.Equal(committed, receipt is not null);
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        var document = ExtensionDocumentRows.Read(connection, null, "fixture-plugin", "tasks", database.ExtensionAssets)!;
        Assert.Equal(committed ? 2 : 1, document.Revision);
        Assert.Equal(committed ? "{\"formatVersion\":1,\"name\":\"after\"}" : "{\"formatVersion\":1,\"name\":\"before\"}",
            System.Text.Encoding.UTF8.GetString(document.Json.Span));
        using var journals = DatabaseConnections.Command(connection, null, "SELECT count(*) FROM main.operation_journals WHERE operation_kind='secretPrepare';");
        Assert.Equal(0L, journals.ExecuteScalar());
        var fields = new SecretFieldStore(instance, database, null);
        foreach (var field in new[] { "cn", "os", "skland", "skport", "kuro", "tajiduo" })
        {
            var key = new SecretFieldKey("fixture-plugin", subject, field);
            var state = await fields.GetStateAsync(key, default);
            Assert.Equal(committed, state.IsConfigured);
            if (!committed) continue;
            var versioned = await fields.ReadVersionedAsync(key, default);
            using var value = Assert.IsType<SecretValue>(versioned.Content);
            Assert.Equal(1, versioned.Revision);
            Assert.Equal(state.SecretId, versioned.SecretId);
            value.Use(text => Assert.True(text.SequenceEqual("synthetic-" + field)));
        }
        new SecretDocumentInventory(instance, database, new()).Verify();
    }
}
