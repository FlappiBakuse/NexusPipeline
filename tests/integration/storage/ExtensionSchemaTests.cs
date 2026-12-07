using NexusPipeline.Platform.Composition;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Extensions;

namespace NexusPipeline.StorageTests;

public sealed class ExtensionSchemaTests
{
    [Fact(DisplayName = "Invalid Saved Plugin Json Is Refused Without Initializing Or Replacing Its Original Bytes")]
    public void PreservesUnknownDocuments()
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "extension-unknown-" + Guid.NewGuid().ToString("N"));
        var instance = new InstanceRoot(new()).OpenOrCreate(root); var database = NexusStateDatabase.CreateFresh(instance, null);
        var bytes = "{\"existing\":1}"u8.ToArray(); var digest = ExtensionDocumentRows.Digest(bytes);
        var operation = ExtensionDocumentRows.Identity(Guid.NewGuid(), "subject", "fixture", "settings", 0, digest);
        database.Write((connection, transaction) => ExtensionDocumentRows.Write(connection, transaction, operation, "fixture", "settings", 0, bytes, digest), durable: true);
        using var current = DatabaseConnections.Open(database.DatabasePath, readOnly: false, allowPooling: true);
        using var command = current.CreateCommand();
        var unknown = "{\"duplicate\":1,\"duplicate\":2}"u8.ToArray();
        command.CommandText = "UPDATE main.extension_documents SET size_bytes=$size,sha256=$sha,content=$content WHERE extension_id='fixture';";
        command.Parameters.AddWithValue("$size", unknown.Length);
        command.Parameters.AddWithValue("$sha", ExtensionDocumentRows.Digest(unknown));
        command.Parameters.AddWithValue("$content", unknown);
        command.ExecuteNonQuery();
        Assert.Throws<System.Text.Json.JsonException>(() => ExtensionDocumentRows.Read(current, null, "fixture", "settings"));
        using (var raw = DatabaseConnections.Command(current, null, "SELECT content FROM extension_documents WHERE extension_id='fixture';"))
            Assert.Equal(unknown, Assert.IsType<byte[]>(raw.ExecuteScalar()));
        Assert.Throws<System.Text.Json.JsonException>(() => database.Write((connection, transaction) => ExtensionDocumentRows.Write(connection, transaction,
            ExtensionDocumentRows.Identity(Guid.NewGuid(), "subject", "fixture", "settings", 1, digest), "fixture", "settings", 1, bytes, digest), false));
        using (var raw = DatabaseConnections.Command(current, null, "SELECT content FROM extension_documents WHERE extension_id='fixture';"))
            Assert.Equal(unknown, Assert.IsType<byte[]>(raw.ExecuteScalar()));
    }
}
