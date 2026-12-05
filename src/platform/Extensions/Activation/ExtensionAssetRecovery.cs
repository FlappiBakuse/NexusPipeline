using System.Globalization;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Extensibility.State;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

internal static class ExtensionAssetRecovery
{
    [SupportedOSPlatform("windows")]
    internal static IReadOnlyList<RegisteredExtension> ReadRegistry(RuntimeInstance instance, NexusStateDatabase database)
    {
        try { return new ExtensionInstallRegistry(instance).Read(); }
        catch (Exception error) when (IsAssetFailure(error))
        {
            database.RecordStorageDiagnostic("extensions/registry.json", "extension_registry_recovery_unverified", null);
            return [];
        }
    }

    [SupportedOSPlatform("windows")]
    internal static void Reconcile(RuntimeInstance instance, NexusStateDatabase database)
    {
        if (database.Recovery.Reason is null) return;
        foreach (var entry in ReadRegistry(instance, database))
        {
            var file = $"plugins/{entry.ExtensionId}";
            try
            {
                database.Write((connection, transaction) =>
                {
                    using var query = DatabaseConnections.Command(connection, transaction,
                        "SELECT 1 FROM extension_assets_rebuilt WHERE extension_id=$0;", entry.ExtensionId);
                    if (query.ExecuteScalar() is not null) return 0;
                    Rebuild(connection, transaction, instance, entry.ExtensionId,
                        path => file = Path.GetRelativePath(new RuntimeLayout(instance).Data, path).Replace('\\', '/'));
                    DatabaseConnections.Execute(connection, transaction, "INSERT INTO extension_assets_rebuilt VALUES($0);", entry.ExtensionId);
                    return 0;
                }, durable: true);
            }
            catch (Exception error) when (IsAssetFailure(error))
            {
                database.RecordStorageDiagnostic(file, "extension_asset_recovery_unverified", entry.ExtensionId);
            }
        }
    }

    private static bool IsAssetFailure(Exception error) => error is IOException or UnauthorizedAccessException or JsonException
        or ArgumentException or FormatException or OverflowException or System.ComponentModel.Win32Exception
        or System.Security.Cryptography.CryptographicException
        or SqliteException;

    private static void Rebuild(SqliteConnection connection, SqliteTransaction transaction, RuntimeInstance instance,
        string extensionId, Action<string> inspecting)
    {
        ExtensionIdentifiers.Require(extensionId);
        var directory = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(instance.RuntimeRoot, "data", "plugins", extensionId));
        if (!Directory.Exists(directory)) return;
        using var parent = StableDirectoryLease.Acquire(directory);
        var images = ReadImages(directory, inspecting);
        var referenced = new Dictionary<string, ExtensionImageInfo>(StringComparer.Ordinal);
        var links = new List<(string Name, string[] Images)>();
        foreach (var path in Directory.EnumerateFiles(directory, "*.json").Take(65))
        {
            inspecting(path);
            if (links.Count == 64) throw new IOException("extension_document_count_limit");
            var name = RuntimeFileNames.DecodeResourceId(Path.GetFileNameWithoutExtension(path));
            ExtensionDataNames.Require(name);
            var bytes = Read(path, 1048576);
            using var document = StrictJson.Parse(bytes);
            var digest = ExtensionDocumentRows.Digest(bytes);
            var operation = Guid.NewGuid();
            RecordOperation(connection, transaction, operation, digest);
            DatabaseConnections.Execute(connection, transaction, """
                INSERT INTO extension_documents(extension_id,name,revision,size_bytes,sha256,operation_id)
                VALUES($0,$1,1,$2,$3,$4);
                """, extensionId, name, bytes.Length, digest, operation);
            var linkPath = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(directory, "image-links", Path.GetFileName(path)));
            if (File.Exists(linkPath)) inspecting(linkPath);
            var ids = File.Exists(linkPath) ? ReadLinks(linkPath, images, referenced) : [];
            links.Add((name, ids));
        }
        foreach (var image in referenced.Values)
        {
            var operation = Guid.NewGuid();
            RecordOperation(connection, transaction, operation, image.Id);
            DatabaseConnections.Execute(connection, transaction, "INSERT INTO extension_images VALUES($0,$1,$2,$3,$4,$5,$6);",
                extensionId, image.Id, image.ContentType, image.SizeBytes, operation, image.Width, image.Height);
        }
        foreach (var (name, ids) in links)
            foreach (var id in ids)
                DatabaseConnections.Execute(connection, transaction, "INSERT INTO extension_image_references VALUES($0,$1,$2);", extensionId, name, id);
    }

    private static Dictionary<string, ExtensionImageInfo> ReadImages(string directory, Action<string> inspecting)
    {
        var path = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(directory, "images"));
        var images = new Dictionary<string, ExtensionImageInfo>(StringComparer.Ordinal);
        if (!Directory.Exists(path)) return images;
        using var parent = StableDirectoryLease.Acquire(path);
        foreach (var item in Directory.EnumerateFiles(path))
        {
            var type = Path.GetExtension(item) switch
            {
                ".png" => "image/png", ".jpg" => "image/jpeg", ".webp" => "image/webp",
                _ => null
            };
            if (type is null) continue;
            inspecting(item);
            var id = Path.GetFileNameWithoutExtension(item);
            ExtensionImageBytes.RequireId(id);
            var info = ExtensionImageBytes.Inspect(type, Read(item, 8388608));
            if (info.Id != id || images.Count >= 32 || !images.TryAdd(id, info))
                throw new IOException("extension_image_unrecognized");
        }
        return images;
    }

    private static string[] ReadLinks(string path, Dictionary<string, ExtensionImageInfo> images,
        Dictionary<string, ExtensionImageInfo> referenced)
    {
        using var links = StrictJson.Parse(Read(path, 4096));
        var ids = links.Deserialize<string[]>() ?? throw new IOException("extension_image_links_unrecognized");
        if (ids.Length > 32 || ids.Distinct(StringComparer.Ordinal).Count() != ids.Length)
            throw new IOException("extension_image_links_unrecognized");
        foreach (var id in ids)
        {
            ExtensionImageBytes.RequireId(id);
            if (!images.TryGetValue(id, out var image)) throw new IOException("extension_image_links_unrecognized");
            referenced.TryAdd(id, image);
        }
        return ids;
    }

    private static byte[] Read(string path, int limit)
    {
        using var input = new FileStream(PhysicalPathPolicy.NormalizeWithoutLinks(path), FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length < 1 || input.Length > limit) throw new IOException("extension_asset_rebuild_size");
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        return bytes;
    }

    private static void RecordOperation(SqliteConnection connection, SqliteTransaction transaction, Guid id, string digest) =>
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO operations(operation_id,subject_id,request_digest,operation_kind,status,created_at)
            VALUES($0,'host:extension-asset-recovery',$1,'extension.asset.recovered','completed',$2);
            """, id, digest, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
}
