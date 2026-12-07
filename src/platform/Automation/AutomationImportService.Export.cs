using NexusPipeline.Platform.Composition;
using Microsoft.Data.Sqlite;
using System.Collections.Immutable;
using System.Security.Cryptography;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Automation;

public sealed partial class AutomationImportService
{
    public PreparedAutomationExport PrepareExport(DateTimeOffset createdAt, Guid? templateScriptId)
    {
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot)
            throw new IOException("automation_export_instance_unbound");
        AutomationCatalog catalog;
        IReadOnlyList<AutomationExportAttachment> attachments;
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
        using (var transaction = DatabaseConnections.BeginRead(connection))
        {
            catalog = database.AutomationConfig.Read(connection, transaction).Catalog;
            new AutomationDefinitionStore(database).VerifyRoots(catalog.Roots);
            catalog = catalog with { Bindings = catalog.Bindings.Select(item => item with { Source = null }).ToImmutableArray() };
            var scripts = templateScriptId is { } selected ? catalog.Scripts.Where(value => value.Id == selected) : catalog.Scripts;
            attachments = ReadAttachments(connection, transaction, scripts.Select(value => value.Id).ToArray());
            transaction.Commit();
        }
        var files = new Dictionary<Guid, FileStream>();
        try
        {
            var bundle = new AutomationBundleCodec(contracts).Encode(catalog, createdAt, templateScriptId,
                attachments.Select(value => new AutomationImportAttachment(value.Id, value.PackagePath, value.SizeBytes, value.Sha256)).ToArray());
            foreach (var asset in attachments) files.Add(asset.Id, AutomationAttachmentFiles.Open(instance, asset.Sha256, asset.SizeBytes));
            return new(bundle, attachments, files);
        }
        catch { foreach (var file in files.Values) file.Dispose(); throw; }
    }

    private static IReadOnlyList<AutomationExportAttachment> ReadAttachments(SqliteConnection connection, SqliteTransaction transaction, Guid[] scripts)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT DISTINCT asset_id,package_path,digest,size_bytes FROM automation_assets
            WHERE script_id IN (SELECT value FROM json_each($0)) ORDER BY asset_id LIMIT 257;
            """, System.Text.Json.JsonSerializer.Serialize(scripts));
        using var reader = command.ExecuteReader();
        var result = new List<AutomationExportAttachment>();
        while (reader.Read())
        {
            if (result.Count == 256) throw new IOException("automation_export_attachment_limit");
            var id = Guid.Parse(reader.GetString(0));
            PhysicalPathPolicy.ValidateRelativePath(reader.GetString(1));
            result.Add(new(id, reader.GetString(1), reader.GetInt64(3), reader.GetString(2)));
        }
        var collisions = result.GroupBy(value => value.PackagePath, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).SelectMany(group => group.Select(value => value.Id)).ToHashSet();
        if (collisions.Count != 0)
            return result.Select(value => collisions.Contains(value.Id)
                ? value with { PackagePath = $"attachments/{value.Id:D}.bin" } : value).ToArray();
        return result.AsReadOnly();
    }
}

internal static class AutomationAttachmentFiles
{
    internal static string DirectoryFor(RuntimeInstance instance) =>
        Path.Combine(new RuntimeLayout(instance).Data, "attachments");

    internal static string PathFor(RuntimeInstance instance, string digest)
    {
        if (!FileTreePolicy.Digest(digest)) throw new IOException("automation_attachment_digest_invalid");
        return PathGuard.Resolve(instance.RuntimeRoot, Path.Combine(DirectoryFor(instance), digest + ".bin"));
    }

    internal static FileStream Open(RuntimeInstance instance, string digest, long size)
    {
        var file = File.OpenRead(PathFor(instance, digest));
        try
        {
            if (file.Length != size || Convert.ToHexStringLower(SHA256.HashData(file)) != digest)
                throw new IOException("automation_attachment_changed");
            file.Position = 0;
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    internal static void Publish(RuntimeInstance instance, IReadOnlyList<AutomationImportAttachment> attachments,
        IReadOnlyDictionary<Guid, string> sources, CancellationToken cancellationToken)
    {
        if (attachments.Count != sources.Count || attachments.Any(asset => !sources.ContainsKey(asset.Id)))
            throw new AutomationDefinitionException("automation_attachment_selection_unbound");
        if (attachments.Count == 0) return;
        Directory.CreateDirectory(PathGuard.Resolve(instance.RuntimeRoot, DirectoryFor(instance)));
        var pending = new Dictionary<string, AtomicFile.StagedFile>(StringComparer.Ordinal);
        try
        {
            foreach (var asset in attachments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var source = Path.GetFullPath(sources[asset.Id]);
                using var input = File.OpenRead(PathGuard.Resolve(Path.GetPathRoot(source)!, source));
                if (input.Length != asset.SizeBytes) throw new IOException("asset_source_changed");
                var bytes = new byte[checked((int)asset.SizeBytes)];
                input.ReadExactly(bytes);
                if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != asset.Sha256) throw new IOException("asset_source_changed");
                var path = PathFor(instance, asset.Sha256);
                if (File.Exists(path))
                {
                    using var existing = Open(instance, asset.Sha256, asset.SizeBytes);
                }
                else if (!pending.ContainsKey(asset.Sha256))
                    pending.Add(asset.Sha256, AtomicFile.Stage(instance.RuntimeRoot, path, bytes));
            }
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var file in pending.Values) file.Publish();
        }
        finally { foreach (var file in pending.Values) file.Dispose(); }
    }

    internal static void Attach(SqliteConnection connection, SqliteTransaction transaction,
        IReadOnlyList<AutomationScript> scripts, IReadOnlyList<AutomationImportAttachment> attachments)
    {
        if (attachments.Count != 0 && scripts.Count == 0) throw new IOException("automation_attachment_requires_script");
        foreach (var asset in attachments)
        {
            using var conflict = DatabaseConnections.Command(connection, transaction,
                "SELECT 1 FROM automation_assets WHERE asset_id=$0 AND (digest<>$1 OR package_path<>$2 OR size_bytes<>$3) LIMIT 1;",
                asset.Id.ToString("D"), asset.Sha256, asset.PackagePath, asset.SizeBytes);
            if (conflict.ExecuteScalar() is not null) throw new IOException("asset_identity_already_published");
            foreach (var script in scripts)
                DatabaseConnections.Execute(connection, transaction, "INSERT INTO automation_assets VALUES($0,$1,$2,$3,$4) ON CONFLICT DO NOTHING;",
                    script.Id, asset.Id, asset.PackagePath, asset.SizeBytes, asset.Sha256);
        }
    }

    internal static void RemoveOwners(SqliteConnection connection, SqliteTransaction transaction, Guid[] scripts, HashSet<string> retired)
    {
        foreach (var script in scripts)
        {
            using var command = DatabaseConnections.Command(connection, transaction,
                "DELETE FROM automation_assets WHERE script_id=$0 RETURNING digest;", script.ToString("D"));
            using var rows = command.ExecuteReader();
            while (rows.Read()) retired.Add(rows.GetString(0));
        }
    }

    internal static void DeleteUnowned(NexusStateDatabase database, HashSet<string> retired)
    {
        if (retired.Count == 0) return;
        using var connection = database.Open();
        foreach (var digest in retired)
        {
            using var command = DatabaseConnections.Command(connection, null,
                "SELECT 1 FROM automation_assets WHERE digest=$0 LIMIT 1;", digest);
            if (command.ExecuteScalar() is not null) continue;
            try { File.Delete(PathFor(database.Instance, digest)); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
