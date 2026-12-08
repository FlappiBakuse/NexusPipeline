using System.Text.Json;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Configuration;

internal sealed record ConfigurationBackupTarget(Guid Id, string Path, FileObjectKind Kind);

internal sealed class ActiveRunBackups(RuntimeInstance instance, InstanceLease lease)
{
    internal static bool HasIncomplete(RuntimeInstance instance, InstanceLease lease)
    {
        lease.VerifyHeld(instance);
        using var connection = lease.OpenState().Open();
        using var incomplete = DatabaseConnections.Command(connection, null,
            "SELECT 1 FROM active_backups WHERE backup_complete=0 LIMIT 1;");
        return incomplete.ExecuteScalar() is not null;
    }

    private readonly RuntimeLayout _layout = new(instance);
    private NexusStateDatabase State => lease.OpenState();

    private sealed record Item(Guid Id, string Target, FileObjectKind Kind, ConfigurationFileFact[] Original);
    private sealed record Backup(Guid Owner, Item Item, bool Edit, bool Complete, bool Restored, ConfigurationFileFact[]? Stopped);

    internal void ReconcileCompleted()
    {
        RequireTrustedState();
        var pending = new List<(Guid Id, string Target)>();
        using (var connection = State.Open())
        using (var command = DatabaseConnections.Command(connection, null, """
            SELECT i.item_id,i.target_path FROM active_backup_items i JOIN active_backups b USING(run_id)
            LEFT JOIN operation_journals j ON j.journal_id=i.item_id
            WHERE b.backup_complete=1 AND ((i.restored=0 AND j.phase='committed') OR
                (i.restored=1 AND i.item_id=(SELECT min(item_id) FROM active_backup_items WHERE run_id=b.run_id)
                AND NOT EXISTS(SELECT 1 FROM active_backup_items WHERE run_id=b.run_id AND restored=0)));
            """))
        using (var rows = command.ExecuteReader())
            while (rows.Read()) pending.Add((Guid.Parse(rows.GetString(0)), rows.GetString(1)));
        foreach (var (id, target) in pending)
        {
            try { ReleaseRestored(id, target); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { Console.Error.WriteLine($"configuration_backup_reconciliation_failed {id:D} {error.Message}"); }
        }
    }

    internal void Preserve(Guid owner, IEnumerable<ConfigurationBackupTarget> targets, bool edit = false)
    {
        lock (lease.ConfigurationBackupGate)
        {
            RequireTrustedState();
            var folder = DirectoryFor(owner, edit);
            var items = targets.Select(target => new Item(target.Id, Target(target.Path), target.Kind, [])).ToArray();
            EnsureRegistration(owner, edit, items, folder);
            for (var index = 0; index < items.Length; index++)
            {
                var item = items[index];
                var original = ConfigurationFileTree.Capture(item.Target, default, OriginalPath(owner, edit, item.Id), true);
                if (Kind(original) != item.Kind) throw Warn(item.Id, "configuration_backup_source_changed");
                items[index] = item with { Original = original };
            }
            State.Write((connection, transaction) =>
            {
                foreach (var item in items)
                    DatabaseConnections.Execute(connection, transaction,
                        "UPDATE active_backup_items SET original_tree_json=$0 WHERE item_id=$1;", Encode(item.Original), item.Id);
                var manifest = Path.Combine(folder, "manifest.json");
                AtomicFile.Write(folder, manifest, RuntimeDocumentFile.Encode(new { owner, resources = items }));
                DatabaseConnections.Execute(connection, transaction,
                    "UPDATE active_backups SET backup_complete=1 WHERE run_id=$0;", owner);
                return true;
            }, durable: true);
        }
    }

    private void EnsureRegistration(Guid owner, bool edit, Item[] items, string folder)
    {
        var appended = State.Write((connection, transaction) =>
        {
            var append = DatabaseConnections.Execute(connection, transaction,
                "UPDATE active_backups SET backup_complete=0 WHERE run_id=$0 AND is_edit=$1 AND backup_complete=1;",
                owner, edit) == 1;
            if (!append)
                DatabaseConnections.Execute(connection, transaction, "INSERT INTO active_backups VALUES($0,$1,0);", owner, edit);
            foreach (var item in items)
                DatabaseConnections.Execute(connection, transaction, """
                    INSERT INTO active_backup_items(item_id,run_id,target_path,original_state,original_tree_json)
                    VALUES($0,$1,$2,$3,'[]');
                    """, item.Id, owner, item.Target, item.Kind.ToString().ToLowerInvariant());
            return append;
        }, durable: true);
        var files = PathGuard.Resolve(folder, "files");
        if (appended)
        {
            if (!Directory.Exists(files)) throw Warn(owner, "configuration_backup_registration_missing");
            return;
        }
        ExclusiveDirectory.Create(folder);
        Directory.CreateDirectory(files);
    }

    internal bool Contains(Guid owner, Guid id)
    {
        RequireTrustedState();
        if (Read(id) is { } backup)
            return backup.Owner == owner ? true : throw Warn(id, "configuration_backup_registration_changed");
        if (OwnedDirectoryTree.Attributes(DirectoryFor(owner, false)) is not null)
            throw Warn(id, "configuration_backup_registration_missing");
        return false;
    }

    internal void RequireProtectedTarget(Guid id, string target)
    {
        var backup = Read(id) ?? throw Warn(id, "configuration_backup_missing");
        if (backup.Restored) throw Warn(id, "configuration_backup_already_restored");
        VerifyTarget(backup, target);
    }

    internal bool Verify(Guid id, string target)
    {
        RequireTrustedState();
        if (Read(id) is not { } backup) return false;
        if (!backup.Restored) Verify(backup, target);
        return true;
    }

    internal void RecordStoppedScene(Guid owner, IEnumerable<Guid> ids)
    {
        lock (lease.ConfigurationBackupGate)
        {
            RequireTrustedState();
            var scenes = new List<(Guid Id, ConfigurationFileFact[] Tree)>();
            foreach (var id in ids)
            {
                if (Read(id) is not { } backup) continue;
                if (backup.Owner != owner || !backup.Complete)
                    throw Warn(id, "configuration_backup_registration_changed");
                if (backup.Restored) continue;
                var current = Capture(Target(backup.Item.Target));
                if (backup.Stopped is null) scenes.Add((id, current));
                else if (!current.SequenceEqual(backup.Stopped)) throw Warn(id, "configuration_backup_scene_changed");
            }
            if (scenes.Count == 0) return;
            State.Write((connection, transaction) =>
            {
                foreach (var (id, tree) in scenes)
                    DatabaseConnections.Execute(connection, transaction,
                        "UPDATE active_backup_items SET stopped_tree_json=$0 WHERE item_id=$1;", Encode(tree), id);
                return true;
            }, durable: true);
        }
    }

    internal void ResumeWriting(Guid owner, IEnumerable<Guid> ids)
    {
        lock (lease.ConfigurationBackupGate)
        {
            RequireTrustedState();
            var resumed = new List<Guid>();
            foreach (var id in ids)
            {
                if (Read(id) is not { } backup || backup.Owner != owner || !backup.Complete || backup.Restored)
                    throw Warn(id, "configuration_backup_registration_changed");
                if (backup.Stopped is not { } stopped) continue;
                if (!Capture(Target(backup.Item.Target)).SequenceEqual(stopped))
                    throw Warn(id, "configuration_backup_scene_changed");
                resumed.Add(id);
            }
            if (resumed.Count == 0) return;
            State.Write((connection, transaction) =>
            {
                foreach (var id in resumed)
                    DatabaseConnections.Execute(connection, transaction,
                        "UPDATE active_backup_items SET stopped_tree_json=NULL WHERE item_id=$0;", id);
                return true;
            }, durable: true);
        }
    }

    internal bool MatchesStoppedScene(Guid id, string target) =>
        Read(id) is { Stopped: { } stopped, Restored: false } backup &&
        Capture(Verify(backup, target)).SequenceEqual(stopped);

    internal void RequireStoppedScene(Guid id, string target, string? spent = null)
    {
        if (Read(id) is not { Stopped: { } stopped, Restored: false } backup) return;
        var current = Capture(VerifyTarget(backup, target));
        if (current.SequenceEqual(stopped)) return;
        if (spent is not null && (current.SequenceEqual(backup.Item.Original) ||
            current.Length == 0 && Capture(spent).SequenceEqual(stopped))) return;
        throw Warn(id, "configuration_backup_scene_changed");
    }

    internal void StageOriginal(Guid id, string target, string destination)
    {
        var backup = Read(id) ?? throw Warn(id, "configuration_backup_missing");
        Verify(backup, target);
        var copied = ConfigurationFileTree.Capture(OriginalPath(backup.Owner, backup.Edit, id), default, destination, false);
        if (!copied.SequenceEqual(backup.Item.Original)) throw Warn(id, "configuration_backup_contents_changed");
    }

    internal void ReleaseRestored(Guid id, string target)
    {
        lock (lease.ConfigurationBackupGate)
        {
            if (Read(id) is not { } backup) return;
            if (!backup.Restored && !Capture(Verify(backup, target)).SequenceEqual(backup.Item.Original))
                throw Warn(id, "configuration_backup_restored_scene_changed");
            var finished = State.Write((connection, transaction) =>
            {
                DatabaseConnections.Execute(connection, transaction, "UPDATE active_backup_items SET restored=1 WHERE item_id=$0;", id);
                using var remaining = DatabaseConnections.Command(connection, transaction,
                    "SELECT NOT EXISTS(SELECT 1 FROM active_backup_items WHERE run_id=$0 AND restored=0);", backup.Owner.ToString("D"));
                return (long)remaining.ExecuteScalar()! == 1;
            }, durable: true);
            if (!finished) return;
            CleanRestoredBackup(backup.Owner, backup.Edit);
            State.Write((connection, transaction) =>
                DatabaseConnections.Execute(connection, transaction, "DELETE FROM active_backups WHERE run_id=$0;", backup.Owner), durable: true);
        }
    }

    private void CleanRestoredBackup(Guid owner, bool edit)
    {
        var folder = DirectoryFor(owner, edit);
        if (File.Exists(folder)) throw Warn(owner, "configuration_backup_unrecognized_file");
        if (!Directory.Exists(folder)) return;
        var files = PathGuard.Resolve(folder, "files");
        var manifest = PathGuard.Resolve(folder, "manifest.json");
        if (Directory.EnumerateFileSystemEntries(folder).Any(path => path != files && path != manifest) ||
            File.Exists(files) || Directory.Exists(manifest)) throw Warn(owner, "configuration_backup_unrecognized_file");
        if (Directory.Exists(files))
        {
            using var connection = State.Open();
            using var command = DatabaseConnections.Command(connection, null,
                "SELECT item_id,original_tree_json FROM active_backup_items WHERE run_id=$0;", owner.ToString("D"));
            using var rows = command.ExecuteReader();
            var known = new Dictionary<string, ConfigurationFileFact[]>(StringComparer.Ordinal);
            while (rows.Read()) known.Add(Guid.Parse(rows.GetString(0)).ToString("N"), Decode(rows.GetString(1)));
            var children = Directory.GetFileSystemEntries(files).Select(path => PathGuard.Resolve(files, path)).ToArray();
            foreach (var child in children)
                if (!known.TryGetValue(Path.GetFileName(child), out var original) || !Capture(child).SequenceEqual(original))
                    throw Warn(owner, "configuration_backup_contents_changed");
            foreach (var child in children)
                if (Directory.Exists(child)) OwnedDirectoryTree.DeleteDirectory(child);
                else File.Delete(child);
            Directory.Delete(files);
        }
        File.Delete(manifest);
        Directory.Delete(folder);
    }

    private string Verify(Backup backup, string expectedTarget)
    {
        var item = backup.Item;
        var target = VerifyTarget(backup, expectedTarget);
        var original = Capture(OriginalPath(backup.Owner, backup.Edit, item.Id));
        if (Kind(original) != item.Kind || !original.SequenceEqual(item.Original))
            throw Warn(item.Id, "configuration_backup_contents_changed");
        return target;
    }

    private string VerifyTarget(Backup backup, string expectedTarget)
    {
        RequireTrustedState();
        if (!backup.Complete) throw Warn(backup.Item.Id, "configuration_backup_incomplete");
        var target = Target(backup.Item.Target);
        return target.Equals(expectedTarget, StringComparison.OrdinalIgnoreCase) ? target :
            throw Warn(backup.Item.Id, "configuration_backup_target_changed");
    }

    private Backup? Read(Guid id)
    {
        using var connection = State.Open();
        using var command = DatabaseConnections.Command(connection, null, """
            SELECT b.run_id,b.is_edit,b.backup_complete,i.target_path,i.original_state,i.original_tree_json,i.stopped_tree_json,i.restored
            FROM active_backup_items i JOIN active_backups b USING(run_id) WHERE i.item_id=$0;
            """, id.ToString("D"));
        using var row = command.ExecuteReader();
        if (!row.Read()) return null;
        var item = new Item(id, row.GetString(3), Enum.Parse<FileObjectKind>(row.GetString(4), ignoreCase: true), Decode(row.GetString(5)));
        return new(Guid.Parse(row.GetString(0)), item, row.GetBoolean(1), row.GetBoolean(2), row.GetBoolean(7),
            row.IsDBNull(6) ? null : Decode(row.GetString(6)));
    }

    private void RequireTrustedState()
    {
        lease.VerifyHeld(instance);
        if (State.Recovery.RequiresConfirmation) throw new IOException("configuration_backup_state_recovery_required");
    }

    private string Target(string target)
    {
        target = PathGuard.Resolve(target, target);
        var runtime = Path.GetFullPath(instance.RuntimeRoot);
        if (Path.GetDirectoryName(target) is not { } parent || !Directory.Exists(parent) || Within(runtime, target) || Within(target, runtime))
            throw new IOException("configuration_backup_target_unverified");
        return target;
    }

    private static bool Within(string root, string path) => root.Equals(path, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private string DirectoryFor(Guid owner, bool edit) =>
        PathGuard.Resolve(_layout.Backups, (edit ? "active_edit_" : "active_") + owner.ToString("N")[..8]);

    private string OriginalPath(Guid owner, bool edit, Guid id) => PathGuard.Resolve(DirectoryFor(owner, edit),
        Path.Combine("files", id.ToString("N")));
    private static FileObjectKind Kind(ConfigurationFileFact[] tree) => tree.FirstOrDefault()?.Kind ?? FileObjectKind.Missing;
    private static ConfigurationFileFact[] Capture(string path) => ConfigurationFileTree.Capture(path, default, null, false);
    private static string Encode(ConfigurationFileFact[] tree) => JsonSerializer.Serialize(tree, RuntimeDocumentFile.Json);
    private static ConfigurationFileFact[] Decode(string json) => JsonSerializer.Deserialize<ConfigurationFileFact[]>(json, RuntimeDocumentFile.Json)
        ?? throw new IOException("configuration_backup_contents_changed");

    private static IOException Warn(Guid id, string code)
    {
        Console.Error.WriteLine($"{code} {id:D}");
        return new(code);
    }
}
