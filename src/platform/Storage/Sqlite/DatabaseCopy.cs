using System.Security.Cryptography;
using NexusPipeline.Platform.Settings;

namespace NexusPipeline.Platform.Storage.Sqlite;

internal sealed class DatabaseCopy
{
    private readonly string _root;
    private readonly PhysicalObjectIdentity _identity;
    private readonly Dictionary<string, ConfigFingerprint> _files;
    private readonly PhysicalObjectIdentity _parent;

    private DatabaseCopy(string root, PhysicalObjectIdentity identity, Dictionary<string, ConfigFingerprint> files)
    {
        _root = root; _identity = identity; _files = files;
        _parent = PhysicalObjectIdentity.Read(Path.GetDirectoryName(root)!);
    }

    internal static DatabaseCopy Capture(string root, PhysicalObjectIdentity identity)
    {
        root = PathGuard.Resolve(root, root);
        if (PhysicalObjectIdentity.Read(root) != identity) throw new IOException("inspection_copy_replaced");
        var files = Directory.EnumerateFileSystemEntries(root).ToDictionary(path => path, path =>
        {
            path = PathGuard.Resolve(root, path);
            if (!Known(path) || !File.Exists(path)) throw new IOException("inspection_copy_unknown_entry");
            using var input = File.OpenRead(path);
            var length = input.Length;
            return new ConfigFingerprint(length, ConfigFingerprint.HashFile(input, length, default, null));
        }, StringComparer.OrdinalIgnoreCase);
        Console.Error.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { kind = "startup.database-copy-capture",
            digestReadBytes = files.Values.Sum(file => file.Length) }));
        return new(root, identity, files);
    }

    internal void Discard()
    {
        using var timing = StartupProfile.Measure("database.discard");
        var parent = Path.GetDirectoryName(_root)!;
        if (PhysicalObjectIdentity.Read(parent) != _parent) throw new IOException("inspection_copy_replaced");
        // Capture verifies the whole group before any file is removed.
        var current = Capture(_root, _identity)._files;
        if (_files.Count != current.Count || _files.Any(file => !current.TryGetValue(file.Key, out var observed) || observed != file.Value))
            throw new IOException("inspection_copy_changed");
        foreach (var file in current.Keys) File.Delete(PathGuard.Resolve(_root, file));
        Console.Error.WriteLine(System.Text.Json.JsonSerializer.Serialize(new { kind = "startup.database-copy-delete",
            digestReadBytes = current.Values.Sum(file => file.Length) }));
        Directory.Delete(PathGuard.Resolve(parent, _root));
    }

    private static bool Known(string path) => Path.GetFileName(path) == DatabaseLayout.FileName;
}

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
