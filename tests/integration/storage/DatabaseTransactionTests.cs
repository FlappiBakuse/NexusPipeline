using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Runtime.Versioning;
using System.Buffers.Binary;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class DatabaseTransactionTests
{
    [Fact(DisplayName = "An Exception Reverts All Business Rows In The Transaction")]
    public void RollsBackState()
    {
        var (_, _, database) = Create();
        var operation = new OperationIdentity(Guid.NewGuid(), "fixture", new string('a', 64), "fixture.database");
        Assert.Throws<IOException>(() => database.Write<bool>((connection, transaction) =>
        {
            OperationRows.Accept(connection, transaction, operation, DateTimeOffset.UtcNow);
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "UPDATE main.startup_registration_current SET command_json=x'7b7d' WHERE singleton=1;";
            command.ExecuteNonQuery();
            throw new IOException("fixture_interrupted");
        }, false));
        Assert.Equal(0L, Scalar(database.DatabasePath, "SELECT count(*) FROM operations;"));
        Assert.Equal(DBNull.Value, Scalar(database.DatabasePath,
            "SELECT command_json FROM startup_registration_current;"));
    }

    [Fact(DisplayName = "A Foreign Key Rejects An Orphan At Commit")]
    public void RejectsCrossDomainOrphans()
    {
        var (_, _, database) = Create();
        var operation = Guid.NewGuid();
        Assert.Throws<SqliteException>(() => database.Write((connection, transaction) =>
        {
            InsertDocument(connection, transaction, operation);
            return true;
        }, false));
        Assert.Equal(0L, Scalar(database.DatabasePath,
            "SELECT count(*) FROM extension_documents;"));
    }

    [Fact(DisplayName = "Deferred Foreign Keys Permit Child First Publication Within A Transaction")]
    public void CompletesDeferredParents()
    {
        var (_, _, database) = Create();
        var operation = new OperationIdentity(Guid.NewGuid(), "fixture", new string('a', 64), "fixture.database");
        database.Write((connection, transaction) =>
        {
            InsertDocument(connection, transaction, operation.OperationId);
            OperationRows.Accept(connection, transaction, operation, DateTimeOffset.UtcNow);
            return true;
        }, false);
        Assert.Equal(operation.OperationId.ToString("D"), Scalar(database.DatabasePath,
            "SELECT operation_id FROM extension_documents;"));
        Assert.False(database.Accept(operation, DateTimeOffset.UtcNow).IsNew);
    }

    [Fact(DisplayName = "Maintenance Observes Committed State While The Live Writer Has Uncommitted Changes")]
    public void ObservesLiveMaintenancePeer()
    {
        var (_, instance, database) = Create();
        var operation = new OperationIdentity(Guid.NewGuid(), "fixture", new string('a', 64), "fixture.database");
        using var writer = DatabaseConnections.Open(database.DatabasePath, allowPooling: false, readOnly: false);
        using var write = writer.BeginTransaction(deferred: false);
        OperationRows.Accept(writer, write, operation, DateTimeOffset.UtcNow);
        using var update = DatabaseConnections.Command(writer, write,
            "UPDATE main.startup_registration_current SET command_json=x'7b7d' WHERE singleton=1;");
        Assert.Equal(1, update.ExecuteNonQuery());

        var observed = NexusStateDatabase.ObserveMaintenancePeer(instance);
        Assert.Equal(instance.InstanceId, observed.InstanceId);
        Assert.Equal(database.DatabasePath, observed.DatabasePath);
        Assert.Equal("maintenance_observation_is_read_only",
            Assert.Throws<IOException>(() => observed.Accept(operation, DateTimeOffset.UtcNow)).Message);
        Assert.Equal(0L, Scalar(observed.DatabasePath, "SELECT count(*) FROM operations;"));

        write.Commit();
        Assert.Equal(1L, Scalar(observed.DatabasePath, "SELECT count(*) FROM operations;"));
    }

    private static void InsertDocument(SqliteConnection connection, SqliteTransaction transaction, Guid operation)
    {
        var content = "{}"u8.ToArray();
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO main.extension_documents VALUES('fixture','settings',1,$content,$digest,$operation);";
        command.Parameters.AddWithValue("$content", content.Length);
        command.Parameters.AddWithValue("$digest", Convert.ToHexStringLower(SHA256.HashData(content)));
        command.Parameters.AddWithValue("$operation", operation.ToString("D")); command.ExecuteNonQuery();
    }

    private static object? Scalar(string path, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open(); using var command = connection.CreateCommand(); command.CommandText = sql;
        return command.ExecuteScalar();
    }

    private static (string Root, RuntimeInstance Instance, NexusStateDatabase Database) Create()
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var instance = new InstanceRoot(new ContractReader()).OpenOrCreate(Path.Combine(root, "runtime"));
        return (root, instance, NexusStateDatabase.CreateFresh(instance, null));
    }
}
