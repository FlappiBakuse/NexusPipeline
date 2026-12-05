using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Storage.Recovery;

namespace NexusPipeline.Platform.Storage.Sqlite;

public sealed record DatabaseFileEvidence(string Name, long SizeBytes, string Sha256);

public sealed record DatabaseInspection(Guid InstanceId, string SchemaDigest, string NativeVersion,
    string DiagnosticCopyRoot, IReadOnlyList<DatabaseFileEvidence> SourceFiles)
{
    internal DatabaseCopy? OwnedCopy { get; init; }
}

public static class DatabaseInspector
{
    public static DatabaseInspection Inspect(string databasePath, Guid instanceId, string diagnosticRoot)
    {
        using var timing = StartupProfile.Measure("database.inspect");
        var database = PhysicalPathPolicy.NormalizeWithoutLinks(databasePath);
        var sourceRoot = Path.GetDirectoryName(database)!;
        var destination = PhysicalPathPolicy.NormalizeWithoutLinks(diagnosticRoot);
        var relative = Path.GetRelativePath(sourceRoot, destination);
        if (!Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new IOException("Diagnostic copy must be outside database input directory");
        try
        {
            using (var source = DatabaseConnections.Open(database, readOnly: true, allowPooling: false))
            using (var snapshot = DatabaseConnections.BeginRead(source))
            {
                VerifyIdentity(source, instanceId, snapshot);
                DatabaseSchema.VerifyCatalog(source, snapshot);
                VerifyIntegrity(source, snapshot);
            }
            Directory.CreateDirectory(destination);
            var copyRoot = Path.Combine(destination, Guid.NewGuid().ToString("N"));
            ExclusiveDirectory.Create(copyRoot);
            var identity = PhysicalObjectIdentity.Read(copyRoot);
            var copy = Path.Combine(copyRoot, DatabaseLayout.FileName);
            NexusStateDatabase.CopySnapshot(database, copy);
            string version;
            using (var connection = DatabaseConnections.Open(copy, readOnly: true, allowPooling: false))
            using (var snapshot = DatabaseConnections.BeginRead(connection))
            {
                VerifyIdentity(connection, instanceId, snapshot);
                DatabaseSchema.VerifyCatalog(connection, snapshot);
                VerifyIntegrity(connection, snapshot);
                using var native = DatabaseConnections.Command(connection, snapshot, "SELECT sqlite_version();");
                version = (string)native.ExecuteScalar()!;
            }
            using var bytes = File.OpenRead(copy);
            return new(instanceId, DatabaseSchema.Digest, version, copyRoot,
                [new(DatabaseLayout.FileName, bytes.Length, Convert.ToHexStringLower(SHA256.HashData(bytes)))])
                { OwnedCopy = DatabaseCopy.Capture(copyRoot, identity) };
        }
        catch (SqliteException error) { throw new IOException("unrecognized_or_corrupt_database", error); }
    }

    internal static void VerifyIdentity(SqliteConnection connection, Guid instanceId, SqliteTransaction? transaction)
    {
        using var query = DatabaseConnections.Command(connection, transaction, "PRAGMA application_id;");
        if (!Equals(query.ExecuteScalar(), (long)NexusStateDatabase.ApplicationId))
            throw new IOException("state_database_identity_unrecognized");
        query.CommandText = "PRAGMA user_version;";
        if (!Equals(query.ExecuteScalar(), (long)NexusStateDatabase.Version))
            throw new IOException("state_database_version_unrecognized");
        query.CommandText = "SELECT instance_id FROM state_identity WHERE singleton=1 AND format_version=$0;";
        query.Parameters.AddWithValue("$0", NexusStateDatabase.Version);
        if (!Equals(query.ExecuteScalar(), instanceId.ToString("D")))
            throw new IOException("state_database_instance_mismatch");
    }

    internal static void VerifyIntegrity(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = DatabaseConnections.Command(connection, transaction, "PRAGMA quick_check;");
        if (!Equals(command.ExecuteScalar(), "ok")) throw new IOException("database_integrity_failure");
        command.CommandText = "PRAGMA foreign_key_check;";
        using var rows = command.ExecuteReader();
        if (rows.Read()) throw new IOException("database_foreign_key_failure");
    }
}

[Flags]
internal enum DatabaseDomain
{
    Runtime = 1, Automation = 2, Configuration = 4, Records = 8,
    Notifications = 16, Extensions = 32, System = 64, Content = 128, All = 255
}

internal static class DatabaseLayout
{
    internal static readonly DatabaseDomain[] Domains = [DatabaseDomain.Runtime, DatabaseDomain.Automation,
        DatabaseDomain.Configuration, DatabaseDomain.Records, DatabaseDomain.Notifications,
        DatabaseDomain.Extensions, DatabaseDomain.System, DatabaseDomain.Content];

    internal const string FileName = "nexus.db";

    internal static string RuntimePath(RuntimeInstance instance) => RuntimePath(instance.RuntimeRoot);
    internal static string RuntimePath(string runtimeRoot) => Path.Combine(runtimeRoot, "state", FileName);

    internal static void RequireInstance(NexusStateDatabase database, RuntimeInstance instance)
    {
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot ||
            !StringComparer.OrdinalIgnoreCase.Equals(database.DatabasePath, RuntimePath(instance)))
            throw new IOException("database_instance_unbound");
    }
}

public interface IDatabaseStartupAdmission
{
    void Verify(DatabaseInspection inspection);
}
