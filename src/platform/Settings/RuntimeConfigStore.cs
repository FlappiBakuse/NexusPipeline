using System.Text.Json;
using System.Text.Json.Serialization;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Security;

namespace NexusPipeline.Platform.Settings;

internal sealed record RuntimeConfigSnapshot(string Revision, IReadOnlyDictionary<string, JsonElement> Files,
    IReadOnlyList<RuntimeConfigDiagnostic> Diagnostics)
{
    internal bool SettingsInvalid => Diagnostics.Any(item => item.FileName is "settings.json" or RuntimeConfigStore.PendingFile);
    internal IReadOnlyDictionary<string, ulong> Hashes { get; init; } = new Dictionary<string, ulong>();
    internal IReadOnlyDictionary<string, string> JudgementSources { get; init; } = new Dictionary<string, string>();
    internal AutomationConfigStore.Definitions? Automation { get; init; }
    internal HostSettings? Settings { get; init; }
    internal bool DebugEnabled { get; init; }
}

internal sealed class RuntimeConfigConflictException() : IOException("config_revision_conflict_refresh_or_overwrite");

internal sealed class RuntimeConfigStore : IDisposable
{
    internal const string PendingFile = ".commit-pending.json";
    private const string RevisionFile = ".revision.json";
    internal static readonly string[] Names = ["settings.json", "interface.json", "notifications.json",
        .. AutomationConfigStore.Files];
    private static readonly ConcurrentDictionary<string, object> Gates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConditionalWeakTable<SqliteTransaction, DatabasePublication> Publications = new();
    private readonly object _gate;
    private readonly RuntimeInstance _instance;
    private readonly string _directory;
    private readonly Action? _beforeCapture;
    private readonly FileSystemWatcher? _watcher;
    private readonly FileSystemWatcher? _judgementWatcher;
    private int _dirty = 1;
    private RuntimeConfigSnapshot? _current;
    private RuntimeConfigSnapshot? _documents;
    internal event Action? Changed;

    private sealed record Target(string FileName, ulong? Before, ulong? After, PhysicalObjectIdentity? Identity);
    private sealed record Pending(Guid Revision, Target[] Targets,
        Guid? PublicationId, bool NotificationPublication, bool Ready)
    {
        [JsonConstructor]
        private Pending(Guid revision, Target[] targets) : this(revision, targets, null, false, false) { }
    }
    private sealed record Content(byte[] Bytes, ConfigFingerprint Fingerprint, PhysicalObjectIdentity Identity);
    private sealed record CapturedTarget(Target Target, string Path, string Staged, string Retained);
    private sealed record DatabasePublication(RuntimeConfigStore Store, string ExpectedRevision, Guid Id,
        Dictionary<string, byte[]?> Changes, Func<Exception>? Conflict, bool NotificationPublication);

    internal RuntimeConfigStore(RuntimeInstance instance, bool watch, Action? beforeCapture)
    {
        _instance = instance;
        _directory = new RuntimeLayout(instance).Config;
        _beforeCapture = beforeCapture;
        _gate = Gates.GetOrAdd(_directory, static _ => new());
        if (!watch) return;
        _watcher = Watch(_directory);
        try { _judgementWatcher = Watch(new RuntimeLayout(instance).Judgements); }
        catch { _watcher.Dispose(); throw; }
    }

    private FileSystemWatcher Watch(string directory)
    {
        var watcher = new FileSystemWatcher(PhysicalPathPolicy.NormalizeWithoutLinks(directory))
        {
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size,
        };
        watcher.Changed += OnChange;
        watcher.Created += OnChange;
        watcher.Deleted += OnChange;
        watcher.Renamed += OnChange;
        watcher.Error += (_, _) => MarkChanged();
        try { watcher.EnableRaisingEvents = true; return watcher; }
        catch { watcher.Dispose(); throw; }
    }

    internal void Initialize(byte[]? settingsBytes = null)
    {
        lock (_gate)
        {
            if (!TryRecover(out _) || File.Exists(PathFor(RevisionFile)) || Names.Any(name => File.Exists(PathFor(name))))
                return;
            var defaults = Names.ToDictionary(name => name, name => name switch
            {
                "settings.json" => settingsBytes ?? RuntimeDocumentFile.Encode(HostSettings.Default),
                "interface.json" => InterfacePreferences.InitialBytes(_instance.InstanceId),
                NotificationConfigDocument.FileName => RuntimeDocumentFile.Encode(NotificationConfigDocument.Empty),
                "emulators.json" => RuntimeDocumentFile.Encode(AutomationConfigStore.EmulatorDocument.Empty),
                _ => RuntimeDocumentFile.Encode(Array.Empty<object>())
            }, StringComparer.Ordinal);
            Publish(defaults.ToDictionary(pair => pair.Key, pair => (byte[]?)pair.Value), new Dictionary<string, Content>(), default, null, false);
        }
    }

    internal RuntimeConfigSnapshot Read(bool refresh)
    {
        lock (_gate)
        {
            if (!refresh && Volatile.Read(ref _dirty) == 0 && _current is { } current) return current;
            Interlocked.Exchange(ref _dirty, 0);
            _current = Inspect(out _);
            return _current;
        }
    }

    internal JsonElement ReadDocument(string name)
    {
        if (!Names.Contains(name, StringComparer.Ordinal)) throw new ArgumentException("config_target_invalid", nameof(name));
        lock (_gate)
        {
            if (!TryRecover(out _)) throw new IOException("config_commit_pending");
            var content = ReadFile(PathFor(name), 2097152) ?? throw new IOException("config_file_missing");
            using var parsed = StrictJson.Parse(content.Bytes);
            return parsed.RootElement.Clone();
        }
    }

    internal RuntimeConfigSnapshot Save(string expectedRevision, IReadOnlyDictionary<string, JsonElement> changes, bool overwrite)
    {
        if (changes.TryGetValue(HostSettingsDocument.FileName, out var settings) &&
            settings.ValueKind == JsonValueKind.Object && settings.TryGetProperty("debug", out _))
            throw new RuntimeConfigValidationException([new(HostSettingsDocument.FileName, 1, "settings_debug_disk_only", "debug")]);
        return Save(expectedRevision, changes.ToDictionary(pair => pair.Key, pair => (byte[]?)RuntimeDocumentFile.Encode(pair.Value),
            StringComparer.Ordinal), overwrite, default, null, false, preserveDebug: true);
    }

    internal void PrepareInside(SqliteConnection connection, SqliteTransaction transaction, string expectedRevision,
        Dictionary<string, byte[]?> changes, Func<Exception>? conflict, Guid? notificationOperationId)
    {
        var notificationPublication = notificationOperationId is not null;
        if (notificationPublication && (changes.Count != 1 || !changes.ContainsKey(NotificationConfigDocument.FileName)))
            throw new ArgumentException("config_targets_invalid", nameof(changes));
        if (Publications.TryGetValue(transaction, out var existing))
        {
            if (existing.ExpectedRevision != expectedRevision || existing.NotificationPublication || notificationPublication ||
                !StringComparer.OrdinalIgnoreCase.Equals(existing.Store._directory, _directory))
                throw new RuntimeConfigConflictException();
            foreach (var (name, bytes) in changes) existing.Changes.Add(name, bytes);
            return;
        }
        var id = notificationOperationId ?? Guid.NewGuid();
        var table = notificationPublication ? "main.notification_config_publication" : "main.config_publication";
        using var command = DatabaseConnections.Command(connection, transaction,
            $"INSERT INTO {table} VALUES(1,$0) ON CONFLICT(singleton) DO UPDATE SET publication_id=excluded.publication_id;", id.ToString("D"));
        command.ExecuteNonQuery();
        Publications.Add(transaction, new(this, expectedRevision, id, changes, conflict, notificationPublication));
    }

    internal static void Commit(SqliteTransaction transaction, Action commit)
    {
        if (!Publications.TryGetValue(transaction, out var publication)) { commit(); return; }
        try
        {
            _ = publication.Store.Save(publication.ExpectedRevision, publication.Changes, publicationId: publication.Id,
                commit: commit, notificationPublication: publication.NotificationPublication, overwrite: false);
        }
        catch (RuntimeConfigConflictException) when (publication.Conflict is not null) { throw publication.Conflict(); }
    }

    internal static void UpdatePreparedBindingDocument(SqliteTransaction transaction, byte[] bytes)
    {
        if (!Publications.TryGetValue(transaction, out var publication)) throw new IOException("config_publication_missing");
        publication.Changes["bindings.json"] = bytes;
    }

    internal RuntimeConfigSnapshot Save(string expectedRevision, Dictionary<string, byte[]?> changes, bool overwrite,
        Guid? publicationId, Action? commit, bool notificationPublication, bool preserveDebug = false)
    {
        if (changes.Count is 0 or > 8201 || changes.Any(pair => !IsTarget(pair.Key) || pair.Value is null && !IsJudgementTarget(pair.Key)) ||
            (publicationId is null) != (commit is null)) throw new ArgumentException("config_targets_invalid");
        lock (_gate)
        {
            var current = Inspect(out var before);
            if (current.Diagnostics.Any(item => item.FileName == PendingFile)) throw new IOException("config_commit_pending");
            if (!overwrite && current.Revision != expectedRevision) throw new RuntimeConfigConflictException();
            if (preserveDebug && current.DebugEnabled && changes.GetValueOrDefault(HostSettingsDocument.FileName) is { } settingsBytes)
            {
                using var settings = StrictJson.Parse(settingsBytes);
                if (settings.RootElement.ValueKind == JsonValueKind.Object)
                    changes[HostSettingsDocument.FileName] = HostSettingsDocument.WithDebug(settings.RootElement);
            }
            var candidate = before.ToDictionary(pair => pair.Key, pair => pair.Value.Bytes, StringComparer.Ordinal);
            foreach (var (name, bytes) in changes)
            {
                if (IsJudgementTarget(name) && !before.ContainsKey(name) && ReadFile(PathFor(name), JudgementDocument.MaximumBytes) is not null)
                    throw new RuntimeConfigConflictException();
                if (bytes is null) candidate.Remove(name);
                else candidate[name] = bytes;
            }
            var diagnostics = ConfigDocuments.Parse(candidate.Where(pair => !IsJudgementTarget(pair.Key)).ToDictionary(),
                _instance.InstanceId, out _, out var automation, out _, out _).ToList();
            _ = ReadJudgements(automation, name => candidate.TryGetValue(name, out var bytes) ? bytes :
                changes.ContainsKey(name) ? null : ReadFile(PathFor(name), JudgementDocument.MaximumBytes)?.Bytes, diagnostics);
            if (diagnostics.Any(item => changes.ContainsKey(item.FileName) || !current.Diagnostics.Contains(item)))
                throw new RuntimeConfigValidationException(diagnostics);
            Publish(changes, before, publicationId, commit, notificationPublication);
            _current = Inspect(out _);
            Changed?.Invoke();
            return _current;
        }
    }

    private RuntimeConfigSnapshot Inspect(out Dictionary<string, Content> contents)
    {
        contents = new(StringComparer.Ordinal);
        if (!TryRecover(out var pendingError))
            return new("", new Dictionary<string, JsonElement>(), [pendingError!]);
        var errors = new List<RuntimeConfigDiagnostic>();
        var revision = ReadFile(PathFor(RevisionFile), 2097152)?.Fingerprint.XxHash64.ToString("x16") ?? "";
        foreach (var name in Names)
        {
            try
            {
                if (ReadFile(PathFor(name), 2097152) is { } file) contents.Add(name, file);
                else errors.Add(new(name, 1, "config_file_missing", null));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                errors.Add(new(name, 1, "config_file_unreadable", null));
            }
        }
        var documentVersion = Fingerprint(revision, contents);
        if (_documents?.Revision != documentVersion || errors.Count != 0)
        {
            errors.AddRange(ConfigDocuments.Parse(contents.ToDictionary(pair => pair.Key, pair => pair.Value.Bytes, StringComparer.Ordinal),
                _instance.InstanceId, out var files, out var automation, out var settings, out var debugEnabled));
            _documents = new(documentVersion, files, errors.ToArray())
                { Automation = automation, Settings = settings, DebugEnabled = debugEnabled };
        }
        var documents = _documents;
        errors = new(documents.Diagnostics);
        var observed = contents;
        var judgement = ReadJudgements(documents.Automation, name =>
        {
            var file = ReadFile(PathFor(name), JudgementDocument.MaximumBytes);
            if (file is not null) observed.Add(name, file);
            return file?.Bytes;
        }, errors);
        var version = Fingerprint(revision, contents);
        return documents with { Revision = version, Diagnostics = errors.ToArray(), JudgementSources = judgement,
            Hashes = contents.ToDictionary(pair => pair.Key, pair => pair.Value.Fingerprint.XxHash64, StringComparer.Ordinal) };
    }

    private static string Fingerprint(string revision, Dictionary<string, Content> contents)
    {
        var signature = string.Join('|', contents.Select(pair => FormattableString.Invariant(
            $"{pair.Key}:{pair.Value.Fingerprint.Length}:{pair.Value.Fingerprint.LastWriteTimeUtc.Ticks}:{pair.Value.Fingerprint.XxHash64:x16}")));
        return ConfigFingerprint.Hash(System.Text.Encoding.UTF8.GetBytes(revision + "|" + signature)).ToString("x16");
    }

    private static IReadOnlyDictionary<string, string> ReadJudgements(AutomationConfigStore.Definitions? automation,
        Func<string, byte[]?> read, List<RuntimeConfigDiagnostic> diagnostics)
    {
        var sources = new Dictionary<string, string>(StringComparer.Ordinal);
        if (automation is null) return sources;
        foreach (var item in automation.Scripts)
        {
            if (item.Judgement.JudgementScriptPath is not { } filename) continue;
            var name = "judgements/" + filename;
            try
            {
                if (read(name) is { } bytes) sources.Add(filename, JudgementDocument.Decode(bytes));
                else diagnostics.Add(new("scripts.json", 1, "automation_judgement_source_missing", filename));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
            { diagnostics.Add(new("scripts.json", 1, "automation_judgement_source_invalid", filename)); }
        }
        return sources;
    }

    private void Publish(Dictionary<string, byte[]?> changes, Dictionary<string, Content> before,
        Guid? publicationId, Action? commit, bool notificationPublication)
    {
        foreach (var (name, bytes) in changes)
        {
            var staged = PathFor(name + ".tmp");
            if (bytes is null) File.Delete(staged);
            else RuntimeDocumentFile.Stage(staged, bytes, durable: true);
        }
        var targets = changes.Select(pair => new Target(pair.Key, before.GetValueOrDefault(pair.Key)?.Fingerprint.XxHash64,
            pair.Value is { } bytes ? ConfigFingerprint.Hash(bytes) : null, before.GetValueOrDefault(pair.Key)?.Identity)).ToArray();
        var judgementTargets = before.Keys.Concat(changes.Keys).Where(IsJudgementTarget).Distinct(StringComparer.Ordinal);
        foreach (var name in Names.Concat(judgementTargets))
        {
            var actual = ReadFile(PathFor(name), Limit(name));
            var expected = before.GetValueOrDefault(name);
            if (actual?.Fingerprint != expected?.Fingerprint || actual?.Identity != expected?.Identity)
                throw new RuntimeConfigConflictException();
        }
        var pending = new Pending(Guid.NewGuid(), targets, publicationId, notificationPublication, false);
        var marker = RuntimeDocumentFile.Encode(pending);
        if (marker.Length > StrictJson.MaximumBytes) throw new IOException("config_commit_too_large");
        RuntimeDocumentFile.Replace(PathFor(PendingFile), marker, durable: true);
        try
        {
            _beforeCapture?.Invoke();
            foreach (var target in pending.Targets.Select(item => Paths(pending, item)))
                Capture(target, before.GetValueOrDefault(target.Target.FileName));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            try { Finish(pending, committed: false); }
            catch (Exception rollback) when (rollback is IOException or UnauthorizedAccessException)
            { error.Data["config_capture_rollback"] = rollback; }
            if (error is RuntimeConfigConflictException) throw;
            throw new RuntimeConfigConflictException();
        }
        if (commit is null) RuntimeDocumentFile.Replace(PathFor(PendingFile), RuntimeDocumentFile.Encode(pending with { Ready = true }), durable: true);
        else commit();
        try { Finish(pending, committed: true); }
        catch (UnauthorizedAccessException error) { throw new IOException("config_commit_recovery_required", error); }
    }

    private static void Capture(CapturedTarget target, Content? expected)
    {
        if (expected is not null) File.Move(target.Path, target.Retained);
        var retained = ReadFile(target.Retained, Limit(target.Target.FileName));
        if (retained?.Identity != expected?.Identity || retained?.Fingerprint != expected?.Fingerprint ||
            File.Exists(target.Path) || Directory.Exists(target.Path))
            throw new RuntimeConfigConflictException();
    }

    private CapturedTarget Paths(Pending pending, Target target) => new(target,
        PathFor(target.FileName), PathFor(target.FileName + ".tmp"), PathFor($"{target.FileName}.{pending.Revision:N}.before"));

    private bool TryRecover(out RuntimeConfigDiagnostic? diagnostic)
    {
        diagnostic = null;
        try { Recover(default); return true; }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        {
            diagnostic = new(PendingFile, error is JsonException json ? json.LineNumber.GetValueOrDefault() + 1 : 1,
                "config_commit_recovery_required", null);
            return false;
        }
    }

    private void Recover(Guid? committedPublication)
    {
        if (ReadFile(PathFor(PendingFile), 2097152) is not { } marker) return;
        using var json = StrictJson.Parse(marker.Bytes);
        var pending = json.RootElement.Deserialize<Pending>(RuntimeDocumentFile.Json);
        if (pending is null || pending.Revision == Guid.Empty || pending.PublicationId == Guid.Empty ||
            pending.NotificationPublication && (pending.PublicationId is null ||
                pending.Targets is not [{ FileName: NotificationConfigDocument.FileName }]) ||
            pending.Targets is not { Length: >= 1 and <= 8201 } ||
            pending.Targets.Any(target => target is null || string.IsNullOrEmpty(target.FileName) || !IsTarget(target.FileName) ||
                (target.Before is null) != (target.Identity is null) ||
                target.After is null && !IsJudgementTarget(target.FileName)) ||
            pending.Targets.Select(target => target.FileName).Distinct(StringComparer.Ordinal).Count() != pending.Targets.Length)
            throw new IOException("config_commit_unrecognized");
        var committed = pending.Ready || pending.PublicationId is { } publicationId &&
            (publicationId == committedPublication || HasCommit(publicationId, pending.NotificationPublication));
        // A completed replacement or the published revision also survives a restored older database.
        committed |= (ReadFile(PathFor(RevisionFile), 2097152)?.Bytes.AsSpan().SequenceEqual(RuntimeDocumentFile.Encode(pending.Revision)) ?? false) ||
            pending.Targets.Where(target => target.After is not null && target.After != target.Before).Any(target =>
            {
                var paths = Paths(pending, target);
                return !File.Exists(paths.Staged) && ReadFile(paths.Path, Limit(target.FileName))?.Fingerprint.XxHash64 == target.After;
            });
        Finish(pending, committed);
    }

    private void Finish(Pending pending, bool committed)
    {
        var targets = pending.Targets.Select(target => Paths(pending, target)).ToArray();
        if (committed)
        {
            var publish = targets.Where(RequiresPublication).ToArray();
            foreach (var target in publish)
            {
                try { File.Move(target.Staged, target.Path); }
                catch (IOException) when (File.Exists(target.Path) || Directory.Exists(target.Path))
                { throw new RuntimeConfigConflictException(); }
            }
            RuntimeDocumentFile.Replace(PathFor(RevisionFile), RuntimeDocumentFile.Encode(pending.Revision));
            foreach (var target in targets) File.Delete(target.Retained);
        }
        else
        {
            foreach (var target in targets)
            {
                if (File.Exists(target.Retained)) File.Move(target.Retained, target.Path);
            }
            foreach (var target in targets) File.Delete(target.Staged);
        }
        File.Delete(PathFor(PendingFile));
    }

    private static bool RequiresPublication(CapturedTarget capture)
    {
        var (target, path, staged, retained) = capture;
        var limit = Limit(target.FileName);
        var original = ReadFile(retained, limit);
        if (original is not null && (original.Identity != target.Identity || original.Fingerprint.XxHash64 != target.Before))
            throw new RuntimeConfigConflictException();
        var current = ReadFile(path, limit);
        var candidate = ReadFile(staged, limit);
        if (candidate is null && current?.Fingerprint.XxHash64 == target.After) return false;
        if (current is not null || Directory.Exists(path) || candidate?.Fingerprint.XxHash64 != target.After ||
            (original is null) != (target.Before is null))
        {
            throw new RuntimeConfigConflictException();
        }
        return true;
    }

    private bool HasCommit(Guid publicationId, bool notificationPublication)
    {
        if (notificationPublication)
        {
            using var state = NexusStateDatabase.OpenCurrent(_instance, readOnly: true);
            using var receipt = DatabaseConnections.Command(state, null,
                "SELECT 1 FROM notification_config_publication WHERE singleton=1 AND publication_id=$0;", publicationId.ToString("D"));
            return receipt.ExecuteScalar() is not null;
        }
        using var database = DatabaseConnections.Open(DatabaseLayout.RuntimePath(_instance), readOnly: true, allowPooling: true);
        using var command = DatabaseConnections.Command(database, null,
            "SELECT 1 FROM main.config_publication WHERE singleton=1 AND publication_id=$0;", publicationId.ToString("D"));
        return command.ExecuteScalar() is not null;
    }

    private static Content? ReadFile(string path, int limit)
    {
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length > limit) throw new IOException("config_file_too_large");
            var bytes = new byte[input.Length];
            input.ReadExactly(bytes);
            return new(bytes, new(bytes.Length, File.GetLastWriteTimeUtc(input.SafeFileHandle), ConfigFingerprint.Hash(bytes)),
                PhysicalObjectIdentity.Read(input.SafeFileHandle));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static int Limit(string name) => IsJudgementTarget(name) ? JudgementDocument.MaximumBytes : StrictJson.MaximumBytes;

    private static bool IsTarget(string name) => Names.Contains(name, StringComparer.Ordinal) || IsJudgementTarget(name);

    internal static bool IsJudgementTarget(string name) => name.StartsWith("judgements/", StringComparison.Ordinal) &&
        JudgementDocument.IsFileName(name[11..]);

    private string PathFor(string file) => PhysicalPathPolicy.NormalizeWithoutLinks(file.StartsWith("judgements/", StringComparison.Ordinal)
        ? Path.Combine(new RuntimeLayout(_instance).Judgements, file[11..]) : Path.Combine(_directory, file));
    private void OnChange(object sender, FileSystemEventArgs change) => MarkChanged();

    private void MarkChanged()
    {
        Interlocked.Exchange(ref _dirty, 1);
        Changed?.Invoke();
    }
    public void Dispose()
    {
        _judgementWatcher?.Dispose();
        _watcher?.Dispose();
    }
}

internal sealed class RuntimeConfigValidationException(IReadOnlyList<RuntimeConfigDiagnostic> diagnostics)
    : IOException("config_validation_failed")
{
    internal IReadOnlyList<RuntimeConfigDiagnostic> Diagnostics { get; } = diagnostics;
}

internal static class DatabaseConfiguration
{
    private static readonly ConditionalWeakTable<SQLitePCL.sqlite3, RuntimeConfigStore> Stores = new();

    internal static RuntimeConfigStore Open(SqliteConnection connection, SqliteTransaction? transaction)
    {
        var handle = DatabaseConnections.RequireHandle(connection);
        return Stores.GetValue(handle, _ => Bind(connection, transaction, handle));
    }

    private static RuntimeConfigStore Bind(SqliteConnection connection, SqliteTransaction? transaction, SQLitePCL.sqlite3 handle)
    {
        var path = PhysicalPathPolicy.NormalizeSyntax(SQLitePCL.raw.sqlite3_db_filename(handle, "main").utf8_to_string()
            ?? throw new IOException("config_database_unbound"));
        var root = System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(path)!)!;
        using var command = DatabaseConnections.Command(connection, transaction, "SELECT instance_id FROM state_identity WHERE singleton=1;");
        var id = Guid.Parse(command.ExecuteScalar() as string ?? throw new IOException("config_database_unbound"));
        return new(new(id, root, default), watch: false, beforeCapture: null);
    }
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
internal static class RuntimeStorage
{
    internal static NexusStateDatabase Initialize(RuntimeInstance instance, InstanceLease lease)
    {
        lease.VerifyHeld(instance);
        var layout = new RuntimeLayout(instance);
        WindowsSecretDirectory.Initialize(instance);
        layout.CreateUserDirectories(lease.IsSimulation ? Path.Combine(instance.RuntimeRoot, "debug-backup", "desktop-profile") : null);
        var state = lease.OpenState();
        try { new NexusPipeline.Platform.Security.SecretBindingManifest(instance).Reconcile(state, (file, code) => state.RecordStorageDiagnostic(file, code, null)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
        { state.RecordStorageDiagnostic("secrets/bindings.json", "secret_binding_manifest_unverified", null); }
        using var config = new RuntimeConfigStore(instance, watch: false, beforeCapture: null);
        config.Initialize();
        state.Profiles.Reconcile(state, (file, _) => state.RecordStorageDiagnostic(file, "configuration_profile_recovery_unverified", null));
        Extensions.ExtensionAssetRecovery.Reconcile(instance, state);
        using (var connection = state.Open()) state.ExtensionAssets.Recover(connection);
        if (state.StorageDiagnostics.Count == 0 && config.Read(true).Diagnostics.Count == 0)
            NexusPipeline.Platform.Security.SecretPayloadFiles.CollectStartupCandidates(instance, lease);
        return state;
    }
}

public sealed record StartupPresentation(DesktopPreferences Desktop, HostLocale Locale, string Theme)
{
    public static StartupPresentation Read(RuntimeInstance instance, InstanceLease lease)
    {
        lease.VerifyHeld(instance);
        using var config = new RuntimeConfigStore(instance, watch: false, beforeCapture: null);
        var snapshot = config.Read(true);
        var settings = snapshot.Settings ?? HostSettings.Default;
        var preferences = snapshot.Files.TryGetValue("interface.json", out var appearance)
            ? InterfacePreferences.ParseValues(appearance, instance.InstanceId) : null;
        var locale = preferences is { Revision: > 0 }
            ? preferences.Values.Locale == "en-US" ? HostLocale.EnUs : HostLocale.ZhCn : settings.Locale;
        return new(settings.Desktop, locale, preferences?.Values.Theme ?? InterfacePreferences.DefaultTheme);
    }
}
