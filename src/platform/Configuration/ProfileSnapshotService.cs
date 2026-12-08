using NexusPipeline.Platform.Composition;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

public sealed partial class ProfileSnapshotService(RuntimeInstance instance)
{
    private sealed record ConfigurationSnapshotDocument(string Format, int Version, FileTreeSnapshot Tree);

    private static readonly JsonSerializerOptions SnapshotJson = new(JsonSerializerDefaults.Web)
        { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    internal static BlobReference WriteSnapshot(RuntimePayloadStore blobs, FileTreeSnapshot tree) => blobs.PersistPlan(EncodeSnapshot(FileTreePolicy.Freeze(tree)));

    internal static FileTreeSnapshot ReadSnapshot(RuntimePayloadStore blobs, BlobReference manifest, List<IDisposable>? held = null)
    {
        if (manifest.SizeBytes is < 1 or > StrictJson.MaximumBytes || manifest.RelativePath != $"blobs/plans/{manifest.Sha256}.json")
            throw new IOException("configuration_snapshot_reference_invalid");
        var input = blobs.OpenVerified(manifest);
        held?.Add(input);
        try
        {
            return DecodeSnapshot(input);
        }
        catch (Exception error) when (error is ConfigurationException or JsonException or ArgumentException)
        { throw new IOException("configuration_snapshot_invalid", error); }
        finally { if (held is null) input.Dispose(); }
    }

    private static FileTreeSnapshot DecodeSnapshot(Stream input)
    {
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        using var document = StrictJson.Parse(bytes);
        var value = document.Deserialize<ConfigurationSnapshotDocument>(SnapshotJson);
        if (value is null || value.Format != "nexus.configuration.snapshot" || value.Version != 1)
            throw new IOException("configuration_snapshot_format_unknown");
        var tree = FileTreePolicy.Freeze(value.Tree);
        if (!EncodeSnapshot(tree).AsSpan().SequenceEqual(bytes)) throw new IOException("configuration_snapshot_encoding_unknown");
        return tree;
    }

    private static byte[] EncodeSnapshot(FileTreeSnapshot tree) =>
        JsonSerializer.SerializeToUtf8Bytes(new ConfigurationSnapshotDocument("nexus.configuration.snapshot", 1, tree), SnapshotJson);

    private const int MaximumManifestBytes = 8 * 1024 * 1024;
    private readonly RuntimeLayout _layout = new(instance);
    private readonly object _gate = new();
    private readonly ConditionalWeakTable<SqliteTransaction, List<Publication>> _pending = new();

    private sealed record Publication(ConfigurationAddress Address, Guid UserId, Guid ScriptId, string RelativePath, string FileName,
        string? Fingerprint, string? PreviousFingerprint, Guid Id, ProfileTree Content, ProfileVersion Version)
    {
        [System.Text.Json.Serialization.JsonIgnore]
        internal FileTreeSnapshot Tree => Content.Tree;
    }
    private sealed record ProfileTree(FileTreeSnapshot Tree, ConfigurationFileFact[] Files);
    private sealed record ProfileVersion(long Revision, ConfigurationContractStamp Contract, ConfigurationSyntax Syntax);
    private sealed record Manifest(Guid InstanceId, Publication Publication);

    internal void Stage(SqliteConnection connection, SqliteTransaction transaction, AutomationCatalog catalog,
        ConfigurationRevision revision, RuntimePayloadStore blobs, AutomationPath? importedPath)
    {
        var binding = catalog.Bindings.Single(item => item.Id == revision.Address.BindingId);
        var account = catalog.Users.Single(item => item.Id == revision.UserId);
        var script = BindingScriptSource.Resolve(catalog.Scripts.Single(item => item.Id == revision.ScriptId), binding);
        if (revision.Address.ResourceId == BindingConfigurationSource.ResourceId) return;
        var declaration = script.AdapterResources.SingleOrDefault(item => item.ResourceId == revision.Address.ResourceId);
        var upstream = declaration is null ? script.ConfigurationPaths.SingleOrDefault(path =>
            GenericConfigurationPolicy.ResourceId(path) == revision.Address.ResourceId) : script.ConfigurationPaths[declaration.DeclarationIndex];
        if (importedPath is not null && (!script.ConfigurationPaths.Contains(importedPath) || upstream is not null && importedPath != upstream))
            throw new IOException("configuration_profile_upstream_unverified");
        upstream ??= importedPath;

        lock (_gate)
        {
            var prior = Read(connection, transaction, revision.Address, revision.Revision - 1);
            if (prior is not null) Apply(prior);
            var fileName = upstream is null ? prior?.FileName : Path.GetFileName(upstream.RelativePath);
            if (fileName is null) return;
            if (!RuntimeFileNames.IsLeaf(fileName)) throw new IOException("configuration_profile_upstream_unverified");
            var relative = prior?.RelativePath ?? AllocatePath(connection, transaction, revision.Address, account, script);
            var staged = new Publication(revision.Address, revision.UserId, revision.ScriptId, relative, fileName, null,
                prior?.Fingerprint, Guid.NewGuid(), new(revision.Tree, []),
                new(revision.Revision, revision.Contract, declaration?.Syntax ?? Path.GetExtension(fileName).ToLowerInvariant() switch
                {
                    ".json" => ConfigurationSyntax.Json, ".jsonc" => ConfigurationSyntax.JsonWithComments,
                    ".yaml" or ".yml" => ConfigurationSyntax.Yaml, _ => ConfigurationSyntax.Opaque
                }));
            var stage = StagePath(staged, "new");
            Directory.CreateDirectory(stage);
            try
            {
                Materialize(stage, fileName, revision.Tree, blobs);
                var files = ConfigurationFileTree.Capture(stage, default, null, false);
                var fingerprint = ConfigurationFileTree.Fingerprint(files) ?? throw new IOException("configuration_profile_stage_missing");
                Store(connection, transaction, staged with { Fingerprint = fingerprint, Content = new(revision.Tree, files) });
            }
            catch
            {
                OwnedDirectoryTree.DeleteDirectory(stage);
                throw;
            }
        }
    }

    internal void RetireBinding(SqliteConnection connection, SqliteTransaction transaction, Guid bindingId)
    {
        lock (_gate)
        {
            using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT resource_id FROM main.config_profiles WHERE binding_id=$0 AND is_current=1 AND fingerprint IS NOT NULL;", bindingId.ToString("D"));
            var resources = new List<string>();
            using (var rows = command.ExecuteReader()) while (rows.Read()) resources.Add(rows.GetString(0));
            foreach (var resource in resources)
            {
                var current = Read(connection, transaction, new(bindingId, resource))!;
                Apply(current);
                Store(connection, transaction, current with { PreviousFingerprint = current.Fingerprint, Fingerprint = null, Id = Guid.NewGuid() });
            }
        }
    }

    internal FileTreeSnapshot? ReadCurrent(SqliteConnection connection, SqliteTransaction transaction,
        ConfigurationAddress address, Guid userId, Guid scriptId)
    {
        lock (_gate)
        {
            var saved = Read(connection, transaction, address);
            if (saved is null) return null;
            RequireCurrent(saved, userId, scriptId);
            return saved.Tree;
        }
    }

    internal void VerifyCurrentFingerprints(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT relative_path,user_id,automation_id,resource_id,fingerprint
            FROM main.config_profiles WHERE is_current=1 AND fingerprint IS NOT NULL;
            """);
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var path = TargetPath(rows.GetString(0), Guid.Parse(rows.GetString(1)), Guid.Parse(rows.GetString(2)), rows.GetString(3));
            if (ConfigurationFileTree.RetrySharing(() => ConfigurationFileTree.Fingerprint(path)) != rows.GetString(4))
                throw new IOException("configuration_profile_changed");
        }
    }

    internal Stream? OpenCurrentFile(SqliteConnection connection, SqliteTransaction transaction, ConfigurationRevision revision, FileTreeEntry entry)
    {
        lock (_gate)
        {
            var saved = Read(connection, transaction, revision.Address);
            if (saved is null) return null;
            RequireOwner(saved, revision.UserId, revision.ScriptId);
            if (Directory.Exists(StageDirectory(saved.Id)) || !File.Exists(ManifestPath(saved.Address))) Apply(saved);
            if (saved.Version.Revision != revision.Revision || !saved.Tree.Entries.Contains(entry) || entry.Kind != FileObjectKind.File)
                throw new IOException("configuration_profile_changed");
            return OpenFile(saved, entry);
        }
    }

    internal void FreezeCurrentContent(SqliteConnection connection, SqliteTransaction transaction,
        ConfigurationRevision revision, RuntimePayloadStore blobs, CancellationToken cancellation)
    {
        lock (_gate)
        {
            var saved = Read(connection, transaction, revision.Address);
            if (saved is null) return;
            RequireCurrent(saved, revision.UserId, revision.ScriptId);
            if (saved.Tree.Shape != revision.Tree.Shape || !saved.Tree.Entries.SequenceEqual(revision.Tree.Entries))
                throw new IOException("configuration_profile_changed");
            foreach (var entry in saved.Tree.Entries.Where(entry => entry.Kind == FileObjectKind.File))
            {
                using var input = OpenFile(saved, entry);
                blobs.PersistContent(input, new($"blobs/content/{entry.Sha256}.bin", entry.SizeBytes, entry.Sha256!), cancellation);
            }
            if (ConfigurationFileTree.Fingerprint(TargetPath(saved)) != saved.Fingerprint)
                throw new IOException("configuration_profile_changed");
        }
    }

    private FileStream OpenFile(Publication saved, FileTreeEntry entry)
    {
        var relative = saved.Tree.Shape == FileObjectKind.File ? saved.FileName : entry.RelativePath;
        var path = PathGuard.Resolve(TargetPath(saved), relative);
        var expected = saved.Content.Files.SingleOrDefault(fact => fact.RelativePath == relative && fact.Kind == FileObjectKind.File)
            ?? throw new IOException("configuration_profile_changed");
        var stream = ConfigurationFileTree.RetrySharing(() =>
            new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan));
        try
        {
            if (stream.Length != entry.SizeBytes || stream.Length != expected.Size ||
                ConfigFingerprint.HashFile(stream, expected.Size, default, null) != expected.XxHash64)
                throw new IOException("configuration_profile_changed");
            stream.Position = 0;
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }

    private void RequireCurrent(Publication saved, Guid userId, Guid scriptId)
    {
        RequireOwner(saved, userId, scriptId);
        Apply(saved);
    }

    private static void RequireOwner(Publication saved, Guid userId, Guid scriptId)
    {
        if (saved.UserId != userId || saved.ScriptId != scriptId || saved.Fingerprint is null)
            throw new IOException("configuration_profile_owner_changed");
    }

    internal void Commit(SqliteConnection connection, SqliteTransaction transaction, Action commit)
    {
        commit();
        if (!_pending.TryGetValue(transaction, out var publication)) return;
        lock (_gate)
            foreach (var item in publication) Apply(item);
        var retired = publication.Where(item => item.Fingerprint is null).ToArray();
        if (retired.Length == 0) return;
        using var cleanup = connection.BeginTransaction(deferred: false);
        foreach (var item in retired)
        {
            using var remove = DatabaseConnections.Command(connection, cleanup,
                """
                UPDATE main.config_profiles SET publication_id=NULL,relative_path=NULL,upstream_filename=NULL,
                    previous_fingerprint=NULL,tree_json=NULL,version_json=NULL WHERE publication_id=$0 AND fingerprint IS NULL;
                """, item.Id.ToString("D"));
            remove.ExecuteNonQuery();
        }
        cleanup.Commit();
    }

    internal void Reconcile(NexusStateDatabase database, Action<string, string> failed)
    {
        var known = new HashSet<ConfigurationAddress>();
        using (var connection = database.Open())
        using (var transaction = DatabaseConnections.BeginRead(connection))
        {
            using var query = DatabaseConnections.Command(connection, transaction,
                "SELECT binding_id,resource_id,revision,publication_id,fingerprint IS NULL FROM config_profiles WHERE publication_id IS NOT NULL;");
            var unresolved = new List<(ConfigurationAddress Address, long Revision)>();
            using (var rows = query.ExecuteReader())
                while (rows.Read())
                {
                    var address = new ConfigurationAddress(Guid.Parse(rows.GetString(0)), rows.GetString(1));
                    known.Add(address);
                    if (rows.GetBoolean(4) || Directory.Exists(StageDirectory(Guid.Parse(rows.GetString(3)))))
                        unresolved.Add((address, rows.GetInt64(2)));
                }
            foreach (var (address, revision) in unresolved)
                try { Apply(Read(connection, transaction, address, revision)!); }
                catch (Exception error) when (IsProfileFailure(error)) { failed(address.ResourceId, error.Message); }
            transaction.Commit();
        }

        if (database.Recovery.Reason is null || !Directory.Exists(ManifestRoot)) return;
        Dictionary<Guid, AutomationBinding> bindings;
        try
        {
            using var connection = database.Open();
            bindings = database.AutomationConfig.Read(connection, null).Catalog.Bindings.ToDictionary(binding => binding.Id);
        }
        catch (Exception error) when (IsProfileFailure(error)) { failed(".manifests", error.Message); return; }
        var blobs = new RuntimePayloadStore(instance, new());
        foreach (var bindingDirectory in Directory.EnumerateDirectories(ManifestRoot))
        foreach (var resource in EnumerateResources(bindingDirectory))
        {
            var path = Path.Combine(resource, "manifest.json");
            try
            {
                var item = ReadManifest(path);
                if (known.Contains(item.Address)) continue;
                if (item.Fingerprint is null) continue;
                if (!bindings.TryGetValue(item.Address.BindingId, out var binding) ||
                    binding.UserId != item.UserId || binding.ScriptId != item.ScriptId)
                    throw new IOException("configuration_profile_owner_changed");
                Apply(item);
                RequireTreeContent(item);
                var revision = new ConfigurationRevision(item.Address, item.Version.Revision, item.UserId, item.ScriptId,
                    item.Version.Contract, item.Tree);
                database.Write((connection, transaction) =>
                {
                    ConfigurationRevisionRows.Insert(connection, transaction, revision, WriteSnapshot(blobs, item.Tree));
                    WriteRow(connection, transaction, item);
                    return 0;
                }, durable: true);
            }
            catch (Exception error) when (IsProfileFailure(error)) { failed(Path.GetRelativePath(_layout.Profiles, path), error.Message); }
        }

        IEnumerable<string> EnumerateResources(string path)
        {
            try { return Directory.GetDirectories(PathGuard.Resolve(ManifestRoot, path)); }
            catch (Exception error) when (IsProfileFailure(error)) { failed(Path.GetRelativePath(_layout.Profiles, path), error.Message); return []; }
        }
    }

    private void RequireTreeContent(Publication item)
    {
        foreach (var entry in item.Tree.Entries.Where(entry => entry.Kind == FileObjectKind.File))
        {
            using var file = OpenFile(item, entry);
            if (file.Length != entry.SizeBytes ||
                Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(file)) != entry.Sha256)
                throw new IOException("configuration_profile_changed");
        }
    }

    private static bool IsProfileFailure(Exception error) => error is IOException or UnauthorizedAccessException or JsonException
        or ConfigurationException or ArgumentException or SqliteException;

    private string ManifestRoot => PathGuard.Resolve(_layout.Profiles, ".manifests");
    private string ManifestPath(ConfigurationAddress address) => PathGuard.Resolve(ManifestRoot,
        Path.Combine(address.BindingId.ToString("D"), RuntimeFileNames.EncodeResourceId(address.ResourceId), "manifest.json"));

    private Publication ReadManifest(string path)
    {
        using var file = new FileStream(PathGuard.Resolve(ManifestRoot, path), FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length is < 1 or > MaximumManifestBytes) throw new IOException("configuration_profile_manifest_invalid");
        var manifest = JsonSerializer.Deserialize<Manifest>(file, RuntimeDocumentFile.Json);
        if (manifest is null || manifest.InstanceId != instance.InstanceId || manifest.Publication is not { } item)
            throw new IOException("configuration_profile_manifest_invalid");
        if (item.Address is null || item.Address.BindingId == Guid.Empty || string.IsNullOrEmpty(item.Address.ResourceId) ||
            item.Version is null || item.Version.Contract is null || item.Version.Revision is < 1 or > 9007199254740991 ||
            item.Id == Guid.Empty || item.UserId == Guid.Empty || item.ScriptId == Guid.Empty ||
            string.IsNullOrEmpty(item.FileName) || !RuntimeFileNames.IsLeaf(item.FileName) ||
            string.IsNullOrEmpty(item.RelativePath) || item.Content is not { Tree: { Entries: not null }, Files: not null } ||
            item.Tree.Entries.Any(entry => entry is null || entry.RelativePath is null) ||
            path != ManifestPath(item.Address))
            throw new IOException("configuration_profile_manifest_invalid");
        ConfigurationRevisionPolicy.ValidateContract(item.Version.Contract);
        return item with { Content = item.Content with { Tree = FileTreePolicy.Freeze(item.Tree) } };
    }

    private void PublishManifest(Publication item)
    {
        var path = ManifestPath(item.Address);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = RuntimeDocumentFile.Encode(new Manifest(instance.InstanceId, item));
        if (bytes.Length > MaximumManifestBytes) throw new IOException("configuration_profile_manifest_too_large");
        AtomicFile.Write(ManifestRoot, path, bytes);
    }

    internal void DiscardUncommitted(SqliteTransaction transaction)
    {
        // Committed staging files remain available for a subsequent read or binding operation to finish.
        if (!_pending.TryGetValue(transaction, out var publication)) return;
        foreach (var item in publication) OwnedDirectoryTree.DeleteDirectory(StagePath(item, "new"));
    }

    private void Store(SqliteConnection connection, SqliteTransaction transaction, Publication item)
    {
        WriteRow(connection, transaction, item);
        _pending.GetOrCreateValue(transaction).Add(item);
    }

    private static void WriteRow(SqliteConnection connection, SqliteTransaction transaction, Publication item)
    {
        DatabaseConnections.Execute(connection, transaction, """
            UPDATE main.config_profiles SET publication_id=NULL,relative_path=NULL,upstream_filename=NULL,
                fingerprint=NULL,previous_fingerprint=NULL,tree_json=NULL,version_json=NULL
            WHERE binding_id=$0 AND resource_id=$1 AND is_current=0 AND publication_id IS NOT NULL;
            """, item.Address.BindingId, item.Address.ResourceId);
        if (DatabaseConnections.Execute(connection, transaction, """
            UPDATE main.config_profiles SET relative_path=$0,upstream_filename=$1,fingerprint=$2,previous_fingerprint=$3,publication_id=$4,
                tree_json=$5,version_json=$6
            WHERE binding_id=$7 AND resource_id=$8 AND revision=$9 AND user_id=$10 AND automation_id=$11 AND is_current=1;
            """, item.RelativePath, item.FileName, item.Fingerprint, item.PreviousFingerprint, item.Id,
            JsonSerializer.Serialize(item.Content, RuntimeDocumentFile.Json), JsonSerializer.Serialize(item.Version, RuntimeDocumentFile.Json),
            item.Address.BindingId, item.Address.ResourceId, item.Version.Revision, item.UserId, item.ScriptId) != 1)
            throw new IOException("configuration_profile_owner_changed");
    }

    private static Publication? Read(SqliteConnection connection, SqliteTransaction transaction, ConfigurationAddress address, long? revision = null)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT user_id,automation_id,relative_path,upstream_filename,fingerprint,previous_fingerprint,publication_id,tree_json,version_json
            FROM main.config_profiles WHERE binding_id=$0 AND resource_id=$1 AND publication_id IS NOT NULL
                AND (revision=$2 OR $2 IS NULL AND is_current=1);
            """, address.BindingId.ToString("D"), address.ResourceId, (object?)revision ?? DBNull.Value);
        using var row = command.ExecuteReader();
        if (!row.Read()) return null;
        return new(address, Guid.Parse(row.GetString(0)), Guid.Parse(row.GetString(1)), row.GetString(2), row.GetString(3),
            row.IsDBNull(4) ? null : row.GetString(4), row.IsDBNull(5) ? null : row.GetString(5), Guid.Parse(row.GetString(6)),
            JsonSerializer.Deserialize<ProfileTree>(row.GetString(7), RuntimeDocumentFile.Json)
                ?? throw new IOException("configuration_profile_tree_invalid"),
            JsonSerializer.Deserialize<ProfileVersion>(row.GetString(8), RuntimeDocumentFile.Json)
                ?? throw new IOException("configuration_profile_manifest_invalid"));
    }

    private string AllocatePath(SqliteConnection connection, SqliteTransaction transaction, ConfigurationAddress address,
        AutomationUser user, AutomationScript script)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT user_id,automation_id,relative_path FROM main.config_profiles WHERE is_current=1 AND fingerprint IS NOT NULL;");
        using var rows = command.ExecuteReader();
        var userName = RuntimeFileNames.ProfileDirectory(user.Name, user.Id);
        var scriptName = RuntimeFileNames.ProfileDirectory(script.Name, script.Id);
        string? knownUser = null, knownScript = null;
        var users = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var scripts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (rows.Read())
        {
            var parts = rows.GetString(2).Split('/');
            if (parts.Length != 3) throw new IOException("configuration_profile_path_invalid");
            if (Guid.Parse(rows.GetString(0)) == user.Id)
            {
                knownUser = parts[0];
                if (Guid.Parse(rows.GetString(1)) == script.Id) knownScript = parts[1];
                else scripts.Add(parts[1]);
            }
            else users.Add(parts[0]);
        }
        userName = knownUser ?? UniqueName(userName, user.Id, users);
        scriptName = knownScript ?? UniqueName(scriptName, script.Id, scripts);
        return $"{userName}/{scriptName}/{RuntimeFileNames.EncodeResourceId(address.ResourceId)}";
    }

    private static string UniqueName(string name, Guid id, HashSet<string> occupied)
    {
        if (!occupied.Contains(name)) return name;
        var expanded = $"{name[..^9]}-{id.ToString("N")[8..]}{name[^9..]}";
        if (occupied.Contains(expanded)) throw new IOException("configuration_profile_identity_collision");
        return expanded;
    }

    private void Apply(Publication item)
    {
        var path = TargetPath(item);
        var staged = StagePath(item, "new");
        var previous = StagePath(item, "old");
        var current = ConfigurationFileTree.RetrySharing(() => ConfigurationFileTree.Fingerprint(path));
        if (current == item.Fingerprint && OwnedDirectoryTree.Attributes(staged) is null)
        {
            if (!File.Exists(ManifestPath(item.Address))) PublishManifest(item);
            if (ConfigurationFileTree.Fingerprint(previous) is { } earlier)
            {
                if (earlier != item.PreviousFingerprint) throw new IOException("configuration_profile_stage_changed");
                OwnedDirectoryTree.DeleteDirectory(previous);
            }
            if (item.Fingerprint is null) Prune(path);
            return;
        }
        if (item.Fingerprint is not null)
        {
            var intended = ConfigurationFileTree.Fingerprint(staged);
            if (intended is null) throw new IOException("configuration_profile_changed");
            if (intended != item.Fingerprint) throw new IOException("configuration_profile_stage_changed");
        }
        var saved = ConfigurationFileTree.Fingerprint(previous);
        if (current != item.PreviousFingerprint && (current is not null || saved != item.PreviousFingerprint) ||
            saved is not null && (current is not null || saved != item.PreviousFingerprint))
            throw new IOException("configuration_profile_changed");
        PublishManifest(item);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        Directory.CreateDirectory(Path.GetDirectoryName(previous)!);
        if (current is not null) Move(path, previous);
        if (item.Fingerprint is not null) Move(staged, path);
        if (saved is not null || current is not null) OwnedDirectoryTree.DeleteDirectory(previous);
        if (item.Fingerprint is null) Prune(path);
        var stageParent = Path.GetDirectoryName(staged)!;
        if (Directory.Exists(stageParent) && !Directory.EnumerateFileSystemEntries(stageParent).Any()) Directory.Delete(stageParent);
    }

    private string TargetPath(Publication item) => TargetPath(item.RelativePath, item.UserId, item.ScriptId, item.Address.ResourceId);

    private string TargetPath(string relative, Guid userId, Guid scriptId, string resourceId)
    {
        var parts = relative.Split('/');
        if (parts.Length != 3 || !parts.All(RuntimeFileNames.IsLeaf) || !parts[0].EndsWith("_" + userId.ToString("N")[..8], StringComparison.Ordinal) ||
            !parts[1].EndsWith("_" + scriptId.ToString("N")[..8], StringComparison.Ordinal) ||
            parts[2] != RuntimeFileNames.EncodeResourceId(resourceId)) throw new IOException("configuration_profile_path_invalid");
        return PathGuard.Resolve(_layout.Profiles, relative);
    }

    private string StageDirectory(Guid id) => PathGuard.Resolve(_layout.Profiles, Path.Combine(".staging", id.ToString("N")));
    private string StagePath(Publication item, string name) => PathGuard.Resolve(StageDirectory(item.Id), name);

    private static void Materialize(string stage, string filename, FileTreeSnapshot tree, RuntimePayloadStore blobs)
    {
        foreach (var entry in tree.Entries)
        {
            var relative = entry.RelativePath.Length == 0 && entry.Kind == FileObjectKind.File ? filename : entry.RelativePath;
            var path = relative.Length == 0 ? stage : PathGuard.Resolve(stage, relative);
            if (entry.Kind == FileObjectKind.Directory) Directory.CreateDirectory(path);
            else
            {
                using var input = blobs.OpenVerified(new($"blobs/content/{entry.Sha256}.bin", entry.SizeBytes, entry.Sha256!));
                using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.SequentialScan);
                input.CopyTo(output);
            }
        }
    }

    private void Move(string from, string to) => ConfigurationFileTree.RetrySharing(() =>
    {
        Directory.Move(PathGuard.Resolve(_layout.Profiles, from), PathGuard.Resolve(_layout.Profiles, to));
        return true;
    });

    private static void Prune(string path)
    {
        var script = Path.GetDirectoryName(path)!;
        var account = Path.GetDirectoryName(script)!;
        foreach (var directory in new[] { script, account })
            if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
    }

}
