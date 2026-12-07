using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class RuntimePayloadReclamationTests
{
    [Fact]
    public void KeepsSharedAndNestedPayloadsUntilEveryBusinessOwnerIsGone()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var (instance, database, lease) = (fixture.Source.Instance, fixture.Source.Database, fixture.Source.Lease);
        var store = new RuntimePayloadStore(instance, new ContractReader());
        var shared = store.PersistContent("shared"u8.ToArray(), default);
        var plan = store.PersistPlan(JsonSerializer.SerializeToUtf8Bytes(new { nested = new { shared.RelativePath, shared.Sha256 } }));
        var orphan = store.PersistContent("orphan"u8.ToArray(), default);
        var backup = Path.Combine(fixture.Source.Root, "payload-copy", "nexus.db");
        database.Write((connection, transaction) =>
        {
            DatabaseConnections.Execute(connection, transaction, "UPDATE startup_registration_current SET pending_json=$0 WHERE singleton=1;",
                JsonSerializer.SerializeToUtf8Bytes(new { plan.RelativePath }));
            return DatabaseConnections.Execute(connection, transaction, "UPDATE startup_registration_current SET command_json=$0 WHERE singleton=1;",
                JsonSerializer.SerializeToUtf8Bytes(new { shared.Sha256 }));
        }, false);

        database.BackupTo(backup);
        RuntimePayloadReclamation.AfterRecovery(instance, database, lease);
        store.Verify(shared);
        store.Verify(plan);
        Assert.Throws<FileNotFoundException>(() => store.Verify(orphan));

        database.Write((connection, transaction) => DatabaseConnections.Execute(connection, transaction, "UPDATE startup_registration_current SET pending_json=NULL WHERE singleton=1;"), false);
        RuntimePayloadReclamation.AfterRecovery(instance, database, lease);
        Assert.Throws<FileNotFoundException>(() => store.Verify(plan));
        store.Verify(shared);

        database.Write((connection, transaction) => DatabaseConnections.Execute(connection, transaction, "UPDATE startup_registration_current SET command_json=NULL WHERE singleton=1;"), false);
        RuntimePayloadReclamation.AfterRecovery(instance, database, lease);
        Assert.Throws<FileNotFoundException>(() => store.Verify(shared));
        using var copied = DatabaseConnections.Open(backup, readOnly: true, allowPooling: true);
        using var command = DatabaseConnections.Command(copied, null, "SELECT bytes FROM runtime_payloads WHERE reference=$0;", shared.RelativePath);
        Assert.Equal("shared"u8.ToArray(), Assert.IsType<byte[]>(command.ExecuteScalar()));
    }
}
