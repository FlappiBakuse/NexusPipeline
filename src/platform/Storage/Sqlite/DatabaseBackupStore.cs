using System.Security.Cryptography;

namespace NexusPipeline.Platform.Storage.Sqlite;

internal static class DatabaseBackupStore
{
    internal static DatabaseBackup Create(NexusStateDatabase database, string destinationPath)
    {
        var destination = PhysicalPathPolicy.NormalizeWithoutLinks(destinationPath);
        if (StringComparer.OrdinalIgnoreCase.Equals(destination, database.DatabasePath))
            throw new IOException("database_backup_destination_invalid");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        NexusStateDatabase.CopySnapshot(database.DatabasePath, destination);
        using var stream = File.OpenRead(destination);
        var digest = Convert.ToHexStringLower(SHA256.HashData(stream));
        return new(destination, database.InstanceId, stream.Length, digest)
        {
            Files = [new(Path.GetFileName(destination), stream.Length, digest)]
        };
    }
}
