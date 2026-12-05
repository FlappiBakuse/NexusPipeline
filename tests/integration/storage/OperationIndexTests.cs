using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Execution;

namespace NexusPipeline.StorageTests;

public sealed class OperationIndexTests
{
    [Theory(DisplayName = "Unknown Or Altered Read Indexes Fail Closed And Preserve Original Bytes")]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void RejectsAlteredIndexes(int kind)
    {
        var instance = CreateInstance(); var database = NexusStateDatabase.CreateFresh(instance, null);
        using (var connection = DatabaseConnections.Open(database.DatabasePath, false, true))
        {
            using var command = connection.CreateCommand();
            command.CommandText = kind switch
            {
                0 => "CREATE INDEX unknown_read ON operations(subject_id);",
                1 => "DROP INDEX operations_parent_read; CREATE UNIQUE INDEX operations_parent_read ON operations(initial_journal_id);",
                _ => "DROP INDEX main.account_run_records_ended_read; CREATE INDEX main.account_run_records_ended_read ON account_run_records(user_id);"
            };
            command.ExecuteNonQuery();
        }
        var before = File.ReadAllBytes(database.DatabasePath);
        Assert.Equal("unsupported_database_catalog", Assert.Throws<IOException>(() => DatabaseInspector.Inspect(database.DatabasePath,
            instance.InstanceId, Path.Combine(instance.RuntimeRoot, "diagnostics"))).Message);
        Assert.Equal(before, File.ReadAllBytes(database.DatabasePath));
    }

    [Fact(DisplayName = "Unbound Cancellation Is Rejected Before Parent Dispatch And By Complete Inventory")]
    public void RejectsUnboundCancellation()
    {
        var instance = CreateInstance(); var database = NexusStateDatabase.CreateFresh(instance, null);
        database.Accept(new OperationIdentity(Guid.NewGuid(), "subject", new string('a', 64), "execution.cancel"), DateTimeOffset.UtcNow);
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = connection.BeginTransaction(deferred: true);
        Assert.Equal("execution_cancel_operation_unbound", Assert.Throws<IOException>(() =>
            ExecutionCancellationRows.RequireRecognizedTargets(connection, transaction, Guid.NewGuid())).Message);
        Assert.Equal("execution_cancel_operation_unbound", Assert.Throws<IOException>(() =>
            ExecutionCancellationRows.RequireRecognizedTargets(connection, transaction, default)).Message);
        Assert.Equal("execution_cancel_operation_unbound", Assert.Throws<IOException>(() =>
            NexusPipeline.Platform.Execution.ExecutionCancellationStore.VerifyInventory(instance, database, new(), 128)).Message);
    }

    private static RuntimeInstance CreateInstance() => new InstanceRoot(new()).OpenOrCreate(Path.Combine(
        Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "operation-index-" + Guid.NewGuid().ToString("N")));
}
