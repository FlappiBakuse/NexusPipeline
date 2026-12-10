using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Settings;

internal enum DebugProfile { Off, Empty, Light, Heavy }
internal enum DebugSeedMode { Fixed, Random }
internal enum DebugStoragePhase { Archiving, Publishing, Active, Restoring }

internal sealed record DebugBackupSummary(DateTimeOffset CreatedAt, int AccountCount, int ScriptCount, int BindingCount, long HistoryCount);
internal sealed record DebugSessionState(bool DebugEnabled, DebugProfile ActiveProfile, int HistoryScale,
    DebugSeedMode SeedMode, int Seed, DebugBackupSummary? BackupSummary)
{
    internal bool IsSimulation => ActiveProfile != DebugProfile.Off;
    internal DebugSimulationExtensions? Extensions { get; } = DebugSimulationData.CreateExtensions(ActiveProfile);
    internal const string Blocked = "debug_mock_mode_blocked";

    internal void RequireReal()
    {
        if (IsSimulation) throw new IOException(Blocked);
    }
}

[SupportedOSPlatform("windows")]
internal sealed class DebugRuntimeCoordinator(RuntimeInstance instance, Action<DebugStoragePhase>? published)
{
    private const int FixedSeed = 1800;
    private static readonly string[] OtherRoots = ["state/nexus.db", "secrets", "extensions/registry.json",
        "extensions/.receipts", "temp/payload-files"];
    private const string InterfaceFile = "data/config/interface.json";
    private readonly RuntimeLayout _layout = new(instance);
    private readonly string _root = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(instance.RuntimeRoot, "debug-backup"));
    private string StateFile => Path.Combine(_root, "state.json");
    private string IntentFile => Path.Combine(_root, "request.json");
    private string Real => Path.Combine(_root, "real");
    internal string DesktopProfile => Path.Combine(_root, "desktop-profile");

    internal DebugRuntimeCoordinator(RuntimeInstance instance) : this(instance, null) { }

    internal sealed record Intent(Guid InstanceId, Guid OperationId, DebugProfile SourceProfile, DebugProfile TargetProfile,
        int HistoryScale, DebugSeedMode SeedMode, int Seed, DateTimeOffset RequestedAt);
    private sealed record Source(string Path, long? Length, long LastWriteUtcTicks);
    private sealed record State(Intent Intent, DebugStoragePhase Phase, DebugBackupSummary BackupSummary,
        Source[] Sources)
    {
        public bool DisableOnRestore { get; init; }
        public bool RestoreVerified { get; init; }
    }

    internal Intent Request(DebugSessionState session, DebugProfile target, int historyScale, DebugSeedMode mode, Guid operationId)
    {
        if (File.Exists(IntentFile)) throw new IOException("debug_switch_pending");
        WindowsSecretDirectory.Protect(_root);
        var intent = new Intent(instance.InstanceId, operationId, session.ActiveProfile, target, historyScale, mode,
            mode == DebugSeedMode.Fixed ? FixedSeed : RandomNumberGenerator.GetInt32(int.MaxValue), DateTimeOffset.Now);
        Write(IntentFile, intent);
        return intent;
    }

    internal void Cancel(Intent intent)
    {
        if (Read<Intent>(IntentFile) == intent) File.Delete(IntentFile);
    }

    internal DebugSessionState PrepareBeforeStartup(InstanceLease lease, bool installing)
    {
        lease.VerifyHeld(instance);
        var state = Read<State>(StateFile);
        var intent = Read<Intent>(IntentFile);
        if (state is null && Directory.Exists(Real)) throw new IOException("debug_archive_state_missing");
        if (lease.Database is not null && (state is not null || intent is not null))
            throw new IOException("debug_storage_already_open");
        if (state is not null || intent is not null) WindowsSecretDirectory.Protect(_root);
        if (state is not null) Validate(state);
        if (intent is not null) Validate(intent);
        if (intent is not null && state is (null or { Phase: DebugStoragePhase.Active }))
            new NotificationConfigPublication(instance).Recover();
        var enabled = state is null or { Phase: DebugStoragePhase.Active } &&
            ReadPermission(_layout.Config, requireValid: state is not null) == true;

        if (state is { Phase: DebugStoragePhase.Archiving }) state = Archive(state);
        if (state is { Phase: DebugStoragePhase.Publishing })
        {
            var restore = intent is { TargetProfile: DebugProfile.Off } ? intent : null;
            var disabled = ReadPermission(_layout.Config, requireValid: false) == false;
            if (restore is not null || disabled) state = BeginRestore(state, restore, disabled);
            else
            {
                state = Publish(state, lease);
                enabled = ReadPermission(_layout.Config, requireValid: true) == true;
            }
        }
        if (state is { Phase: DebugStoragePhase.Restoring })
        {
            Restore(state);
            return Off(!state.DisableOnRestore);
        }
        if (intent is not null && intent.OperationId == state?.Intent.OperationId) { Cancel(intent); intent = null; }

        if (state is not null && (!enabled || intent?.TargetProfile == DebugProfile.Off))
        {
            Restore(BeginRestore(state, intent, disable: !enabled));
            return Off(enabled);
        }
        if (intent is not null)
        {
            if (!enabled || intent.TargetProfile == DebugProfile.Off) Cancel(intent);
            else state = Switch(lease, state, intent);
        }
        if (state is null) return Off(enabled);
        if (installing) throw new IOException(DebugSessionState.Blocked);
        return new(true, state.Intent.TargetProfile, state.Intent.HistoryScale, state.Intent.SeedMode, state.Intent.Seed, state.BackupSummary);
    }

    private static DebugSessionState Off(bool enabled) => new(enabled, DebugProfile.Off, 600, DebugSeedMode.Fixed, FixedSeed, null);

    private State Switch(InstanceLease lease, State? state, Intent intent)
    {
        if (intent.SourceProfile != (state?.Intent.TargetProfile ?? DebugProfile.Off))
            throw new IOException("debug_switch_source_mismatch");
        if (state is null)
        {
            Checkpoint();
            using var read = OpenDatabase(_layout.Database);
            using var configuration = new RuntimeConfigStore(instance, watch: false, beforeCapture: null);
            var config = configuration.Read(true);
            if (!config.DebugEnabled || config.Diagnostics.Count != 0 || config.Automation is not { } automation)
                throw new IOException("debug_source_configuration_invalid");
            var summary = new DebugBackupSummary(DateTimeOffset.UtcNow, automation.Catalog.Users.Length, automation.Scripts.Length,
                automation.Catalog.Bindings.Length, (long)DatabaseConnections.Scalar(read, "SELECT count(*) FROM history_runs;"));
            state = Archive(Save(new(intent, DebugStoragePhase.Archiving, summary, Inventory(instance.RuntimeRoot))));
        }
        else state = Save(state with { Intent = intent, Phase = DebugStoragePhase.Publishing });
        return Publish(state, lease);
    }

    private State Archive(State state)
    {
        if (!Directory.Exists(Real))
        {
            var stage = PathFor(_root, "archive-stage");
            DeleteTree(stage);
            if (!state.Sources.SequenceEqual(Inventory(instance.RuntimeRoot))) throw new IOException("debug_archive_source_changed");
            Copy(state.Sources, instance.RuntimeRoot, stage);
            VerifyInventory(state, stage);
            Directory.Move(stage, Real);
        }
        return Save(state with { Phase = DebugStoragePhase.Publishing });
    }

    private State Publish(State state, InstanceLease lease)
    {
        VerifyInventory(state, Real);
        using var bearer = VerifyArchive();
        ResetWorkspace();
        WindowsSecretDirectory.Initialize(instance);
        _layout.CreateUserDirectories(DesktopProfile);
        using var configuration = new RuntimeConfigStore(instance, watch: false, beforeCapture: null);
        configuration.Initialize(File.ReadAllBytes(PathFor(Real, "data/config/settings.json")));
        var keep = state.Sources.Where(item => item.Path == InterfaceFile ||
            item.Path == "extensions/registry.json" || InTree(item.Path, "extensions/.receipts")).ToArray();
        File.Delete(PathFor(instance.RuntimeRoot, InterfaceFile));
        Copy(keep, Real, instance.RuntimeRoot);
        var database = NexusStateDatabase.CreateDebugGeneration(instance, lease);
        DebugSimulationData.Populate(instance, database, configuration, state.Intent, PathFor(Real, "state/nexus.db"));
        if (bearer is not null)
            new SecretFieldStore(instance, database, null).ApplyAsync(Guid.NewGuid(),
                SecretFieldKey.HostControlBearer(instance.InstanceId), 0, SecretDisposition.Set, bearer, default)
                .GetAwaiter().GetResult();
        var active = Save(state with { Phase = DebugStoragePhase.Active });
        Cancel(state.Intent);
        return active;
    }

    private State BeginRestore(State state, Intent? requested, bool disable) => Save(state with
    {
        Intent = (requested ?? state.Intent) with { SourceProfile = state.Intent.TargetProfile, TargetProfile = DebugProfile.Off },
        Phase = DebugStoragePhase.Restoring, DisableOnRestore = disable
    });

    private void Restore(State state)
    {
        if (!state.RestoreVerified)
        {
            VerifyInventory(state, Real);
            ResetWorkspace();
            WindowsSecretDirectory.Initialize(instance);
            Copy(state.Sources, Real, instance.RuntimeRoot);
            if (!state.Sources.SequenceEqual(Inventory(instance.RuntimeRoot))) throw new IOException("debug_restore_inventory_mismatch");
            if (state.DisableOnRestore)
            {
                using var restored = new RuntimeConfigStore(instance, watch: false, beforeCapture: null);
                var config = restored.Read(true);
                if (config.Settings is not { } settings) throw new IOException("debug_restore_settings_invalid");
                RuntimeDocumentFile.Replace(PathFor(_layout.Config, "settings.json"), HostSettingsDocument.Encode(settings, false), durable: true);
            }
            VerifyRestored(state.DisableOnRestore);
            Save(state with { RestoreVerified = true });
        }
        else
        {
            VerifyRestored(state.DisableOnRestore, verifyIntegrity: true);
            if (!state.Sources.Where(source => InTree(source.Path, "secrets"))
                .SequenceEqual(Inventory(instance.RuntimeRoot, ["secrets"])))
                throw new IOException("debug_restore_credentials_inventory_mismatch");
        }
        DeleteTree(Real);
        File.Delete(IntentFile);
        File.Delete(StateFile);
    }

    private void VerifyRestored(bool disabled, bool verifyIntegrity = false)
    {
        using var connection = OpenDatabase(_layout.Database);
        VerifyDatabase(connection);
        using var config = new RuntimeConfigStore(instance, watch: false, beforeCapture: null);
        var snapshot = config.Read(true);
        if (snapshot.Diagnostics.Count != 0 || snapshot.DebugEnabled == disabled)
            throw new IOException("debug_restore_configuration_invalid");
        using var transaction = DatabaseConnections.BeginRead(connection);
        if (verifyIntegrity) DatabaseInspector.VerifyIntegrity(connection, transaction);
        _ = HostSettingsRows.ReadHead(connection, transaction, config);
        SecretFieldStore.VerifyFiles(instance, connection, transaction);
        new ProfileSnapshotService(instance).VerifyCurrentFingerprints(connection, transaction);
    }

    private SecretValue? VerifyArchive()
    {
        using var connection = OpenDatabase(PathFor(Real, "state/nexus.db"));
        VerifyDatabase(connection);
        var backup = instance with { RuntimeRoot = Real };
        using var configuration = new RuntimeConfigStore(backup, watch: false, beforeCapture: null);
        if (configuration.Read(true) is not { DebugEnabled: true, Diagnostics.Count: 0 })
            throw new IOException("debug_archive_configuration_invalid");
        SecretFieldStore.VerifyFiles(backup, connection);
        return SecretFieldStore.ReadArchivedControlBearer(backup, connection);
    }

    private void VerifyDatabase(SqliteConnection connection)
    {
        DatabaseInspector.VerifyIdentity(connection, instance.InstanceId, null);
        DatabaseSchema.VerifyCatalog(connection, null);
    }

    private static SqliteConnection OpenDatabase(string path)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = new Uri(PhysicalPathPolicy.NormalizeWithoutLinks(path)).AbsoluteUri + "?immutable=1",
            Mode = SqliteOpenMode.ReadOnly, Pooling = false
        }.ToString());
        try { connection.Open(); return connection; }
        catch { connection.Dispose(); throw; }
    }

    private void Checkpoint()
    {
        using var connection = DatabaseConnections.Open(_layout.Database, readOnly: false, allowPooling: false);
        using var command = DatabaseConnections.Command(connection, null, "PRAGMA wal_checkpoint(TRUNCATE);");
        using var result = command.ExecuteReader();
        if (!result.Read() || result.GetInt32(0) != 0 || result.GetInt32(1) != 0 || result.GetInt32(2) != 0)
            throw new IOException("debug_database_checkpoint_busy");
    }

    private static bool? ReadPermission(string config, bool requireValid)
    {
        var path = PathFor(config, "settings.json");
        if (!File.Exists(path)) return null;
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length > StrictJson.MaximumBytes)
        {
            if (requireValid) throw new IOException("debug_permission_invalid");
            return null;
        }
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        try
        {
            using var json = StrictJson.Parse(bytes);
            _ = HostSettingsDocument.Decode(json.RootElement, out _, out var enabled);
            return enabled;
        }
        catch (Exception error) when (error is JsonException or NexusPipeline.Core.Settings.HostSettingsException)
        {
            if (requireValid) throw new IOException("debug_permission_invalid", error);
            return null;
        }
    }

    private void ResetWorkspace()
    {
        var subroots = Roots(instance.RuntimeRoot).ToArray();
        foreach (var relative in subroots) _ = Inventory(instance.RuntimeRoot, [relative]);
        foreach (var relative in subroots) DeleteTree(PathFor(instance.RuntimeRoot, relative));
        File.Delete(PhysicalPathPolicy.NormalizeWithoutLinks(_layout.Database + "-wal"));
        File.Delete(PhysicalPathPolicy.NormalizeWithoutLinks(_layout.Database + "-shm"));
    }

    private static void DeleteTree(string path)
    {
        if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        else File.Delete(path);
    }

    private static Source[] Inventory(string root) => Inventory(root, Roots(root));

    private static Source[] Inventory(string root, IEnumerable<string> roots)
    {
        var result = new List<Source>();
        foreach (var relative in roots)
        {
            var physical = PathFor(root, relative);
            var file = new FileInfo(physical);
            if (file.Exists) Visit(relative, file);
            else if (Directory.Exists(physical)) Visit(relative, new DirectoryInfo(physical));
        }
        return result.OrderBy(item => item.Path, StringComparer.Ordinal).ToArray();

        void Visit(string relative, FileSystemInfo item)
        {
            if (!RuntimeFileNames.IsLeaf(item.Name)) throw new IOException("debug_source_path_invalid");
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("filesystem_reparse_point_rejected");
            result.Add(new(relative, item is FileInfo file ? file.Length : null, item.LastWriteTimeUtc.Ticks));
            if (item is DirectoryInfo directory)
                foreach (var child in directory.EnumerateFileSystemInfos()) Visit(relative + "/" + child.Name, child);
        }
    }

    private static IEnumerable<string> Roots(string root) => OtherRoots.Concat(Children(root, "data", "logs"))
        .Concat(Children(root, "data/logs", "host"));

    private static IEnumerable<string> Children(string root, string relative, string except)
    {
        var physical = PathFor(root, relative);
        return Directory.Exists(physical) ? Directory.EnumerateFileSystemEntries(physical).Select(Path.GetFileName)
            .Where(name => !StringComparer.OrdinalIgnoreCase.Equals(name, except)).Select(name => relative + "/" + name) : [];
    }

    private static void VerifyInventory(State state, string root)
    {
        if (!Directory.Exists(root) || !state.Sources.SequenceEqual(Inventory(root))) throw new IOException("debug_archive_inventory_mismatch");
    }

    private static void Copy(Source[] entries, string from, string to)
    {
        foreach (var entry in entries)
        {
            var target = PathFor(to, entry.Path);
            if (entry.Length is null) { Directory.CreateDirectory(target); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var source = PathFor(from, entry.Path);
            using var reader = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
            using (var writer = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.SequentialScan))
                reader.CopyTo(writer);
            File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(reader.SafeFileHandle));
        }

        foreach (var entry in entries.Where(item => item.Length is null).OrderByDescending(item => item.Path.Count(c => c == '/')))
        {
            var source = PathFor(from, entry.Path);
            var target = PathFor(to, entry.Path);
            Directory.SetLastWriteTimeUtc(target, Directory.GetLastWriteTimeUtc(source));
        }
    }

    private static string PathFor(string root, string relative)
    {
        if (relative.Split('/').Any(part => !RuntimeFileNames.IsLeaf(part))) throw new IOException("debug_source_path_invalid");
        return PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(root, relative));
    }

    private static bool InTree(string path, string root) => path == root || path.StartsWith(root + "/", StringComparison.Ordinal);

    private void Validate(Intent intent)
    {
        if (intent.InstanceId != instance.InstanceId || intent.OperationId == Guid.Empty || !Enum.IsDefined(intent.SourceProfile) ||
            !Enum.IsDefined(intent.TargetProfile) || !Enum.IsDefined(intent.SeedMode) || intent.HistoryScale is not (600 or 2000) ||
            intent.Seed < 0 || intent.SeedMode == DebugSeedMode.Fixed && intent.Seed != FixedSeed)
            throw new IOException("debug_intent_unrecognized");
    }

    private void Validate(State state)
    {
        Validate(state.Intent);
        if (state.BackupSummary is null || state.Sources is null || !Enum.IsDefined(state.Phase) ||
            state.RestoreVerified && state.Phase != DebugStoragePhase.Restoring ||
            state.Sources.Any(item => item is null || item.Length < 0 || string.IsNullOrEmpty(item.Path) ||
                item.LastWriteUtcTicks <= 0 || item.LastWriteUtcTicks > DateTime.MaxValue.Ticks ||
                !OtherRoots.Any(root => InTree(item.Path, root)) &&
                (!item.Path.StartsWith("data/", StringComparison.Ordinal) || InTree(item.Path, "data/logs/host"))) ||
            !state.Sources.Any(item => item is { Path: "state/nexus.db", Length: > 0 }) ||
            !state.Sources.Any(item => item is { Path: "data/.state-receipt.json", Length: > 0 }))
            throw new IOException("debug_state_unrecognized");
    }

    private State Save(State state)
    {
        Write(StateFile, state);
        published?.Invoke(state.Phase);
        return state;
    }

    private static T? Read<T>(string path) where T : class
    {
        path = PhysicalPathPolicy.NormalizeWithoutLinks(path);
        if (!File.Exists(path)) return null;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return JsonSerializer.Deserialize<T>(stream, RuntimeDocumentFile.Json) ?? throw new IOException("debug_state_unrecognized");
    }

    private static void Write<T>(string path, T value) => RuntimeDocumentFile.Replace(path, RuntimeDocumentFile.Encode(value), durable: true);
}
