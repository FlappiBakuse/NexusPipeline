using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class OperationStateTests
{
    [Fact]
    public async Task CompetingWritersPublishOneSuccessorInWal()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var instance = fixture.Source.Instance;
        var contracts = new ContractReader();
        var plan = new RuntimePayloadStore(instance, contracts).PersistPlan("{}"u8.ToArray());
        var id = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        var resources = new[] { "fixture:configuration" };
        var operation = new NexusPipeline.Core.Operations.OperationIdentity(operationId, "fixture:writer", plan.Sha256, "configuration.exchange");
        new OperationRecoveryStore(fixture.Source.Database).AcceptPrepared(operation,
            new(id, operationId, JournalKind.ConfigExchange, JournalPhase.Prepared, 1, plan.RelativePath, plan.Sha256, resources),
            [], DateTimeOffset.UtcNow, null);
        var body = JsonSerializer.SerializeToNode(new
        {
            format = "nexus.execution.journal", version = 1, instanceId = instance.InstanceId,
            journalId = id, operationId, operationKind = "configExchange",
            phase = "prepared", revision = 1L, updatedAt = "2026-10-19T00:00:00Z",
            planPath = plan.RelativePath, planDigest = plan.Sha256, resourceKeys = resources,
            participants = Array.Empty<object>(), receipts = Array.Empty<object>()
        })!.AsObject();
        var store = new OperationStateStore(instance, contracts);
        var initial = store.Create(JsonSerializer.SerializeToUtf8Bytes(body));
        body["revision"] = 2L;
        body["phase"] = "applying";
        var next = JsonSerializer.SerializeToUtf8Bytes(body);
        var results = await Task.WhenAll(Task.Run(Advance), Task.Run(Advance));
        Assert.Single(results, result => result);
        var latest = store.Read(id);
        Assert.Equal(2, latest.Revision);
        Assert.Equal(JournalPhase.Applying, latest.Phase);
        Assert.Equal(initial.Export(), store.ReadAt(id, 1)!.Export());
        Assert.Equal(new long[] { 1, 2 }, store.ReadAllRevisions(id).Select(document => document.Revision));
        Assert.False(Directory.Exists(Path.Combine(instance.RuntimeRoot, "journals")));
        Assert.False(Directory.Exists(Path.Combine(instance.RuntimeRoot, "blobs")));
        using var connection = DatabaseConnections.Open(fixture.Source.Database.DatabasePath, readOnly: true, allowPooling: true);
        using var stored = DatabaseConnections.Command(connection, null, "SELECT bytes FROM runtime_payloads WHERE reference=$0;", plan.RelativePath);
        Assert.Equal("{}"u8.ToArray(), Assert.IsType<byte[]>(stored.ExecuteScalar()));
        using var mode = DatabaseConnections.Command(connection, null, "PRAGMA journal_mode;");
        Assert.Equal("wal", mode.ExecuteScalar());

        bool Advance()
        {
            try { _ = new OperationStateStore(instance, contracts).Append(id, 1, next, null, false); return true; }
            catch (IOException error) when (error.Message == "journal_revision_conflict") { return false; }
        }
    }
}
