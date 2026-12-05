using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

internal sealed class ActiveRunBackups(RuntimeInstance instance, NexusStateDatabase definitions, InstanceLease lease)
{
    private readonly RuntimeLayout _layout = new(instance);
    private NexusStateDatabase State => lease.OpenState();

    private sealed record Resource(Guid JournalId, Guid BindingId, Guid ScriptId, string ResourceId,
        int DeclarationIndex, Guid RootId, string RelativePath, PhysicalObjectIdentity Parent,
        FileObjectKind Kind, ConfigurationFileFact[] Original)
    {
        internal string? PreparedTarget { get; init; }
    }
    private sealed record Backup(Guid RunId, bool Complete, bool Restored, Resource Resource, ConfigurationFileFact[]? StoppedTree);

    internal void Preserve(Guid runId, IReadOnlyList<PreparedRunConfiguration> plans)
    {
        var catalog = new AutomationDefinitionStore(definitions).Read();
        Preserve(runId, catalog, plans.Select(plan => Locate(catalog, plan)).ToArray(), edit: false);
    }

    internal void PreserveEdit(Guid sessionId, AutomationCatalog catalog, AutomationBinding binding, IReadOnlyList<PreparedRunConfiguration> plans)
        => Preserve(sessionId, catalog, plans.Select(plan => LocateEdit(catalog, binding, plan)).ToArray(), edit: true);

    private void Preserve(Guid runId, AutomationCatalog catalog, Resource[] resources, bool edit)
    {
        lock (lease.ConfigurationBackupGate) PreserveInside(runId, catalog, resources, edit);
    }

    private void PreserveInside(Guid runId, AutomationCatalog catalog, Resource[] resources, bool edit)
    {
        var state = State;
        if (state.Recovery.RequiresConfirmation) throw new IOException("configuration_backup_state_recovery_required");
        var directory = DirectoryFor(runId, edit);
        var files = Path.Combine(directory, "files");
        var manifestPath = Path.Combine(directory, "manifest.json");
        var relativeManifest = Path.GetRelativePath(_layout.Data, manifestPath).Replace('\\', '/');

        var exists = state.Write((connection, transaction) =>
        {
            using var update = DatabaseConnections.Command(connection, transaction, """
                UPDATE active_backups SET backup_complete=0,updated_at=$2
                WHERE run_id=$0 AND manifest_relative_path=$1 AND backup_complete=1;
                """, runId.ToString("D"), relativeManifest, Now());
            var append = update.ExecuteNonQuery() == 1;
            if (!append)
            {
                using var add = DatabaseConnections.Command(connection, transaction,
                    "INSERT INTO active_backups VALUES($0,0,$1,$2);", runId.ToString("D"), relativeManifest, Now());
                add.ExecuteNonQuery();
            }
            foreach (var resource in resources)
            {
                using var row = DatabaseConnections.Command(connection, transaction, """
                    INSERT INTO active_backup_resources VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8,$9,'[]',NULL,0);
                    """, resource.JournalId.ToString("D"), runId.ToString("D"), resource.BindingId.ToString("D"),
                    resource.ScriptId.ToString("D"), resource.ResourceId, resource.DeclarationIndex, resource.RootId.ToString("D"),
                    resource.RelativePath, JsonSerializer.Serialize(resource.Parent, RuntimeDocumentFile.Json),
                    resource.Kind.ToString().ToLowerInvariant());
                row.ExecuteNonQuery();
            }
            return append;
        }, durable: true);

        if (!exists)
        {
            ExclusiveDirectory.Create(directory);
            Directory.CreateDirectory(files);
        }
        else if (!Directory.Exists(PhysicalPathPolicy.NormalizeWithoutLinks(files))) throw new IOException("configuration_backup_registration_missing");
        for (var index = 0; index < resources.Length; index++)
        {
            var resource = resources[index];
            var path = Resolve(catalog, resource, resource.PreparedTarget);
            var original = ConfigurationFileTree.Capture(path, copyTo: OriginalPath(runId, resource), flushCopy: true, cancellation: default);
            if ((original.FirstOrDefault()?.Kind ?? FileObjectKind.Missing) != resource.Kind ||
                PhysicalObjectIdentity.Read(Path.GetDirectoryName(path)!) != resource.Parent)
                throw new IOException("configuration_backup_source_changed");
            resources[index] = resource with { Original = original };
        }
        state.Write((connection, transaction) =>
        {
            foreach (var resource in resources)
            {
                using var facts = DatabaseConnections.Command(connection, transaction,
                    "UPDATE active_backup_resources SET original_tree_json=$0 WHERE journal_id=$1 AND run_id=$2;",
                    JsonSerializer.Serialize(resource.Original, RuntimeDocumentFile.Json), resource.JournalId.ToString("D"), runId.ToString("D"));
                if (facts.ExecuteNonQuery() != 1) throw new IOException("configuration_backup_registration_changed");
            }
            using (var list = DatabaseConnections.Command(connection, transaction, """
                SELECT journal_id, resource_id, root_id, relative_path, original_state, original_tree_json
                FROM active_backup_resources WHERE run_id=$0 AND restored=0 ORDER BY journal_id;
                """, runId.ToString("D")))
            using (var rows = list.ExecuteReader())
            {
                var entries = new List<object>();
                while (rows.Read()) entries.Add(new
                {
                    resourceId = rows.GetString(1), rootId = rows.GetString(2), target = rows.GetString(3),
                    kind = rows.GetString(4), backup = "files/" + Guid.Parse(rows.GetString(0)).ToString("N"),
                    original = JsonSerializer.Deserialize<ConfigurationFileFact[]>(rows.GetString(5), RuntimeDocumentFile.Json)
                });
                RuntimeDocumentFile.Replace(manifestPath, RuntimeDocumentFile.Encode(new { runId, resources = entries }), durable: true);
            }
            using var complete = DatabaseConnections.Command(connection, transaction,
                "UPDATE active_backups SET backup_complete=1,updated_at=$0 WHERE run_id=$1 AND backup_complete=0;", Now(), runId.ToString("D"));
            if (complete.ExecuteNonQuery() != 1) throw new IOException("configuration_backup_registration_changed");
            return true;
        }, durable: true);
    }

    internal bool Verify(Guid journalId, string expectedTarget)
    {
        RequireTrustedState();
        var backup = Read(journalId);
        if (backup is null) return false;
        if (backup.Restored) return true;
        _ = Verify(backup, expectedTarget);
        return true;
    }

    internal bool Contains(Guid runId, Guid journalId)
    {
        RequireTrustedState();
        if (Read(journalId) is { } backup)
            return backup.RunId == runId ? true : throw new IOException("configuration_backup_registration_changed");
        if (OwnedDirectoryTree.Attributes(DirectoryFor(runId, false)) is not null)
            throw new IOException("configuration_backup_registration_missing");
        return false;
    }

    internal void RecordStoppedScene(Guid runId, IEnumerable<Guid> journals)
    {
        RequireTrustedState();
        var scenes = new Dictionary<Guid, ConfigurationFileFact[]>();
        var catalog = new AutomationDefinitionStore(definitions).Read();
        foreach (var journalId in journals)
        {
            if (Read(journalId) is not { } backup) continue;
            if (backup.RunId != runId || !backup.Complete || backup.Restored)
                throw new IOException("configuration_backup_registration_changed");
            var target = Resolve(catalog, backup.Resource, null);
            scenes.Add(journalId, ConfigurationFileTree.Capture(target, default, null, false));
        }
        if (scenes.Count == 0) return;
        State.Write((connection, transaction) =>
        {
            foreach (var (journal, tree) in scenes)
            {
                using var update = DatabaseConnections.Command(connection, transaction, """
                    UPDATE active_backup_resources SET stopped_tree_json=$0 WHERE journal_id=$1 AND run_id=$2 AND restored=0;
                    """, JsonSerializer.Serialize(tree, RuntimeDocumentFile.Json), journal.ToString("D"), runId.ToString("D"));
                if (update.ExecuteNonQuery() != 1) throw new IOException("configuration_backup_registration_changed");
            }
            return true;
        }, durable: true);
    }

    internal bool MatchesStoppedScene(Guid journalId, string expectedTarget)
    {
        if (Read(journalId) is not { StoppedTree: { } stopped, Restored: false } backup) return false;
        var target = Verify(backup, expectedTarget);
        return ConfigurationFileTree.Capture(target, default, null, false).SequenceEqual(stopped);
    }

    internal void ReleaseRestored(Guid journalId, string expectedTarget)
    {
        lock (lease.ConfigurationBackupGate) ReleaseRestoredInside(journalId, expectedTarget);
    }

    private void ReleaseRestoredInside(Guid journalId, string expectedTarget)
    {
        var backup = Read(journalId);
        if (backup is null) return;
        if (!backup.Restored)
        {
            var path = Verify(backup, expectedTarget);
            if (!ConfigurationFileTree.Capture(path, default, null, false).SequenceEqual(backup.Resource.Original))
                throw new IOException("configuration_backup_restored_scene_changed");
        }
        var finished = State.Write((connection, transaction) =>
        {
            using var restored = DatabaseConnections.Command(connection, transaction,
                "UPDATE active_backup_resources SET restored=1 WHERE journal_id=$0 AND run_id=$1;", journalId.ToString("D"), backup.RunId.ToString("D"));
            if (restored.ExecuteNonQuery() != 1) throw new IOException("configuration_backup_registration_changed");
            using var remaining = DatabaseConnections.Command(connection, transaction,
                "SELECT count(*) FROM active_backup_resources WHERE run_id=$0 AND restored=0;", backup.RunId.ToString("D"));
            return (long)remaining.ExecuteScalar()! == 0;
        }, durable: true);
        if (!finished) return;
        CleanRestoredBackup(backup.RunId, backup.Resource.DeclarationIndex < 0);
        State.Write((connection, transaction) =>
        {
            using var remove = DatabaseConnections.Command(connection, transaction, "DELETE FROM active_backups WHERE run_id=$0;", backup.RunId.ToString("D"));
            remove.ExecuteNonQuery();
            return true;
        }, durable: true);
    }

    internal void StageOriginal(Guid journalId, string expectedTarget, string destination)
    {
        var backup = Read(journalId) ?? throw new IOException("configuration_backup_missing");
        _ = Verify(backup, expectedTarget);
        var copied = ConfigurationFileTree.Capture(OriginalPath(backup.RunId, backup.Resource), copyTo: destination, cancellation: default, flushCopy: false);
        if (!copied.SequenceEqual(backup.Resource.Original)) throw new IOException("configuration_backup_contents_changed");
    }

    private string Verify(Backup backup, string expectedTarget)
    {
        if (!backup.Complete) throw new IOException("configuration_backup_incomplete");
        RequireTrustedState();
        var path = Resolve(new AutomationDefinitionStore(definitions).Read(), backup.Resource, expectedTarget);
        if (!path.Equals(expectedTarget, StringComparison.OrdinalIgnoreCase))
            throw new IOException("configuration_backup_target_changed");
        var raw = ConfigurationFileTree.Capture(OriginalPath(backup.RunId, backup.Resource), default, null, false);
        if ((raw.FirstOrDefault()?.Kind ?? FileObjectKind.Missing) != backup.Resource.Kind || !raw.SequenceEqual(backup.Resource.Original))
            throw new IOException("configuration_backup_contents_changed");
        return path;
    }

    private void CleanRestoredBackup(Guid runId, bool edit)
    {
        var directory = DirectoryFor(runId, edit);
        if (OwnedDirectoryTree.Attributes(directory) is not { } backupAttributes) return;
        var files = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(directory, "files"));
        var manifest = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(directory, "manifest.json"));
        var filesAttributes = OwnedDirectoryTree.Attributes(files);
        if ((backupAttributes & FileAttributes.Directory) == 0 ||
            (filesAttributes is { } present && (present & FileAttributes.Directory) == 0) ||
            (OwnedDirectoryTree.Attributes(manifest) is { } listing && (listing & FileAttributes.Directory) != 0))
            throw new IOException("configuration_backup_unrecognized_file");
        if (Directory.EnumerateFileSystemEntries(directory).Any(path => Path.GetFileName(path) is not ("manifest.json" or "files")))
            throw new IOException("configuration_backup_unrecognized_file");
        if (filesAttributes is not null)
        {
            using var connection = State.Open();
            using var command = DatabaseConnections.Command(connection, null,
                "SELECT journal_id,original_tree_json FROM active_backup_resources WHERE run_id=$0;", runId.ToString("D"));
            using var rows = command.ExecuteReader();
            var known = new Dictionary<string, ConfigurationFileFact[]>(StringComparer.Ordinal);
            while (rows.Read()) known.Add(Guid.Parse(rows.GetString(0)).ToString("N"),
                JsonSerializer.Deserialize<ConfigurationFileFact[]>(rows.GetString(1), RuntimeDocumentFile.Json) ?? throw InvalidTarget());
            var children = Directory.GetFileSystemEntries(files);
            foreach (var child in children)
                if (!known.TryGetValue(Path.GetFileName(child), out var original) || !ConfigurationFileTree.Capture(child, default, null, false).SequenceEqual(original))
                    throw new IOException("configuration_backup_contents_changed");
            foreach (var child in children)
                if (Directory.Exists(child)) OwnedDirectoryTree.DeleteDirectory(child);
                else File.Delete(PhysicalPathPolicy.NormalizeWithoutLinks(child));
            Directory.Delete(files);
        }
        File.Delete(manifest);
        Directory.Delete(directory);
    }

    private void RequireTrustedState()
    {
        if (State.Recovery.RequiresConfirmation) throw new IOException("configuration_backup_state_recovery_required");
    }

    private Backup? Read(Guid journalId)
    {
        using var connection = State.Open();
        using var query = DatabaseConnections.Command(connection, null, """
            SELECT b.run_id,b.backup_complete,r.restored,r.binding_id,r.script_id,r.resource_id,
                r.declaration_index,r.root_id,r.relative_path,r.parent_identity_json,r.original_state,r.original_tree_json,r.stopped_tree_json
            FROM active_backup_resources r JOIN active_backups b ON b.run_id=r.run_id WHERE r.journal_id=$0;
            """, journalId.ToString("D"));
        using var row = query.ExecuteReader();
        if (!row.Read()) return null;
        var resource = new Resource(journalId, Guid.Parse(row.GetString(3)), Guid.Parse(row.GetString(4)), row.GetString(5),
            row.GetInt32(6), Guid.Parse(row.GetString(7)), row.GetString(8),
            JsonSerializer.Deserialize<PhysicalObjectIdentity>(row.GetString(9), RuntimeDocumentFile.Json) ?? throw InvalidTarget(),
            Enum.Parse<FileObjectKind>(row.GetString(10), ignoreCase: true),
            JsonSerializer.Deserialize<ConfigurationFileFact[]>(row.GetString(11), RuntimeDocumentFile.Json) ?? throw InvalidTarget());
        var stopped = row.IsDBNull(12) ? null : JsonSerializer.Deserialize<ConfigurationFileFact[]>(row.GetString(12), RuntimeDocumentFile.Json)
            ?? throw InvalidTarget();
        return new(Guid.Parse(row.GetString(0)), row.GetBoolean(1), row.GetBoolean(2), resource, stopped);
    }

    private static Resource Locate(AutomationCatalog catalog, PreparedRunConfiguration plan)
    {
        var address = plan.Address;
        var script = ReadScript(catalog, address.BindingId);
        var matches = script.ConfigurationPaths.Select((declaration, index) => (declaration, index))
            .Where(item => ResolveDeclaration(catalog, item.declaration).Equals(plan.Plan.TargetPath, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length != 1) throw InvalidTarget();
        var (path, ordinal) = matches[0];
        var resource = new Resource(plan.Plan.JournalId, address.BindingId, script.Id, address.ResourceId, ordinal, path.RootId,
            path.RelativePath, plan.Plan.ParentIdentity, plan.Plan.Before.Snapshot.Shape, []);
        _ = Resolve(catalog, resource, null);
        return resource;
    }

    private static string Resolve(AutomationCatalog catalog, Resource resource, string? frozenTarget)
    {
        if (resource.DeclarationIndex < 0)
        {
            var editorPath = resource.RootId == Guid.Empty
                ? ConfigurationTargetPaths.Canonical(frozenTarget ?? throw InvalidTarget())
                : ResolveDeclaration(catalog, new(resource.RootId, resource.RelativePath));
            if (resource.RootId == Guid.Empty && Path.GetFileName(editorPath) != resource.RelativePath) throw InvalidTarget();
            if (PhysicalObjectIdentity.Read(Path.GetDirectoryName(editorPath)!) != resource.Parent) throw InvalidTarget();
            return editorPath;
        }
        var script = ReadScript(catalog, resource.BindingId);
        if (script.Id != resource.ScriptId || (uint)resource.DeclarationIndex >= (uint)script.ConfigurationPaths.Length) throw InvalidTarget();
        var declaration = script.ConfigurationPaths[resource.DeclarationIndex];
        if (declaration.RootId != resource.RootId || declaration.RelativePath != resource.RelativePath ||
            !script.AdapterResources.IsEmpty && !script.AdapterResources.Any(item => item.ResourceId == resource.ResourceId &&
                item.DeclarationIndex == resource.DeclarationIndex)) throw InvalidTarget();
        var path = ResolveDeclaration(catalog, declaration);
        if (PhysicalObjectIdentity.Read(Path.GetDirectoryName(path)!) != resource.Parent) throw InvalidTarget();
        return path;
    }

    private static Resource LocateEdit(AutomationCatalog catalog, AutomationBinding binding, PreparedRunConfiguration plan)
    {
        if (plan.Address.BindingId != binding.Id || plan.Plan.Kind != JournalKind.ConfigEdit)
            throw InvalidTarget();
        var target = plan.Plan.TargetPath;
        var root = catalog.Roots.Where(item =>
                target.StartsWith(Path.TrimEndingDirectorySeparator(item.Path) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            .MaxBy(item => item.Path.Length);
        var relative = root is null ? Path.GetFileName(target) : Path.GetRelativePath(root.Path, target).Replace('\\', '/');
        var resource = new Resource(plan.Plan.JournalId, binding.Id, binding.ScriptId, plan.Address.ResourceId, -1, root?.Id ?? Guid.Empty, relative,
            plan.Plan.ParentIdentity, plan.Plan.Before.Snapshot.Shape, []) { PreparedTarget = target };
        if (!Resolve(catalog, resource, target).Equals(target, StringComparison.OrdinalIgnoreCase)) throw InvalidTarget();
        return resource;
    }

    private static AutomationScript ReadScript(AutomationCatalog catalog, Guid bindingId)
    {
        var binding = catalog.Bindings.SingleOrDefault(item => item.Id == bindingId) ?? throw InvalidTarget();
        return BindingScriptSource.Resolve(catalog.Scripts.SingleOrDefault(item => item.Id == binding.ScriptId) ?? throw InvalidTarget(), binding);
    }

    private static string ResolveDeclaration(AutomationCatalog catalog, AutomationPath path)
    {
        if (!AutomationCatalogPolicy.RelativePath(path.RelativePath)) throw InvalidTarget();
        var root = catalog.Roots.SingleOrDefault(item => item.Id == path.RootId) ?? throw InvalidTarget();
        return ConfigurationTargetPaths.Canonical(PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(root.Path, path.RelativePath)));
    }

    private string DirectoryFor(Guid runId, bool edit) => PhysicalPathPolicy.NormalizeWithoutLinks(
        Path.Combine(_layout.Backups, (edit ? "active_edit_" : "active_") + runId.ToString("N")[..8]));
    private string OriginalPath(Guid runId, Resource resource) => PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(DirectoryFor(runId, resource.DeclarationIndex < 0),
        "files", resource.JournalId.ToString("N")));
    private static string Now() => DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
    private static IOException InvalidTarget() => new("configuration_backup_target_unverified");
}
