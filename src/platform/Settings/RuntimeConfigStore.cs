using System.Text.Json;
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
using NexusPipeline.Platform.Security;

namespace NexusPipeline.Platform.Settings;

internal sealed record RuntimeConfigSnapshot(string Revision, IReadOnlyDictionary<string, JsonElement> Files,
    IReadOnlyList<RuntimeConfigDiagnostic> Diagnostics)
{
    internal bool SettingsInvalid => Diagnostics.Any(item => item.FileName == "settings.json");
    internal IReadOnlyDictionary<string, ulong> Hashes { get; init; } = new Dictionary<string, ulong>();
    internal IReadOnlyDictionary<string, string> JudgementSources { get; init; } = new Dictionary<string, string>();
    internal AutomationConfigStore.Definitions? Automation { get; init; }
    internal HostSettings? Settings { get; init; }
    internal bool DebugEnabled { get; init; }
}

internal sealed class RuntimeConfigConflictException() : IOException("config_revision_conflict_refresh_or_overwrite");

internal sealed class RuntimeConfigStore : IDisposable
{
    internal static readonly string[] Names = ["settings.json", "interface.json", "notifications.json", .. AutomationConfigStore.Files];
    private static readonly ConcurrentDictionary<string, object> Gates = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<SqliteTransaction, Publication> Publications = new();
    private readonly object _gate;
    private readonly RuntimeInstance _instance;
    private readonly Action? _beforeWrite;
    private readonly FileSystemWatcher? _configWatcher;
    private readonly FileSystemWatcher? _judgementWatcher;
    private int _dirty = 1;
    private RuntimeConfigSnapshot? _current;
    private RuntimeConfigSnapshot? _documents;
    internal event Action? Changed;

    private sealed record Content(byte[] Bytes, ConfigFingerprint Fingerprint);
    private sealed record Publication(RuntimeConfigStore Store, string Revision, Dictionary<string, byte[]?> Changes,
        Func<Exception>? Conflict)
    {
        internal Guid? NotificationPublication { get; set; }
    }

    internal RuntimeConfigStore(RuntimeInstance instance, bool watch, Action? beforeCapture)
    {
        _instance = instance;
        _beforeWrite = beforeCapture;
        var layout = new RuntimeLayout(instance);
        _gate = Gates.GetOrAdd(layout.Config, static _ => new());
        if (!watch) return;
        _configWatcher = Watch(layout.Config);
        try { _judgementWatcher = Watch(layout.Judgements); }
        catch { _configWatcher.Dispose(); throw; }
    }

    private FileSystemWatcher Watch(string directory)
    {
        var watcher = new FileSystemWatcher(PathGuard.Resolve(_instance.RuntimeRoot, directory))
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
            if (Names.Any(name => File.Exists(PathFor(name)))) return;
            foreach (var name in Names)
                AtomicFile.Write(_instance.RuntimeRoot, PathFor(name), name switch
                {
                    "settings.json" => settingsBytes ?? RuntimeDocumentFile.Encode(HostSettings.Default),
                    "interface.json" => InterfacePreferences.InitialBytes(_instance.InstanceId),
                    "notifications.json" => RuntimeDocumentFile.Encode(NotificationConfigDocument.Empty),
                    "emulators.json" => RuntimeDocumentFile.Encode(AutomationConfigStore.EmulatorDocument.Empty),
                    _ => RuntimeDocumentFile.Encode(Array.Empty<object>())
                });
        }
    }

    internal RuntimeConfigSnapshot Read(bool refresh)
    {
        lock (_gate)
        {
            if (_configWatcher is not null && !refresh && Volatile.Read(ref _dirty) == 0 && _current is { } current) return current;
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
            StringComparer.Ordinal), overwrite, commit: null, preserveDebug: true);
    }

    internal void PrepareInside(SqliteConnection connection, SqliteTransaction transaction, string expectedRevision,
        Dictionary<string, byte[]?> changes, Func<Exception>? conflict, Guid? notificationPublication = null)
    {
        var publication = Publications.GetOrAdd(transaction, _ => new(this, expectedRevision,
            new(StringComparer.Ordinal), conflict));
        if (publication.Revision != expectedRevision || publication.Store._gate != _gate)
            throw new RuntimeConfigConflictException();
        foreach (var (name, bytes) in changes) publication.Changes.Add(name, bytes);
        if (notificationPublication is not null) publication.NotificationPublication = notificationPublication;
    }

    internal static void Commit(SqliteTransaction transaction, Action commit)
    {
        if (!Publications.TryRemove(transaction, out var publication)) { commit(); return; }
        try
        {
            publication.Store.Save(publication.Revision, publication.Changes, false, commit,
                notificationPublication: publication.NotificationPublication);
        }
        catch (RuntimeConfigConflictException) when (publication.Conflict is not null) { throw publication.Conflict(); }
    }

    internal static void Discard(SqliteTransaction transaction) => Publications.TryRemove(transaction, out _);

    internal static void UpdatePreparedBindingDocument(SqliteTransaction transaction, byte[] bytes) =>
        Publications[transaction].Changes["bindings.json"] = bytes;

    internal RuntimeConfigSnapshot Save(string expectedRevision, Dictionary<string, byte[]?> changes, bool overwrite,
        Action? commit = null, bool preserveDebug = false, Guid? notificationPublication = null)
    {
        if (changes.Count is 0 or > 8201 || changes.Any(pair => !IsTarget(pair.Key) || pair.Value is null && !IsJudgementTarget(pair.Key))) throw new ArgumentException("config_targets_invalid");
        lock (_gate)
        {
            var current = Inspect(out var before);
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
            var staged = new Dictionary<string, AtomicFile.StagedFile>(StringComparer.Ordinal);
            var published = new Stack<string>();
            var notificationFile = NotificationConfigDocument.FileName;
            var pending = notificationPublication is null ? null : new NotificationConfigPublication(_instance);
            var pendingWritten = false;
            try
            {
                foreach (var (name, bytes) in changes)
                    if (bytes is not null && (pending is null || name != notificationFile))
                        staged.Add(name, AtomicFile.Stage(_instance.RuntimeRoot, PathFor(name), bytes));
                _beforeWrite?.Invoke();
                if (Inspect(out _).Revision != current.Revision) throw new RuntimeConfigConflictException();
                foreach (var (name, bytes) in changes)
                {
                    try
                    {
                        if (bytes is null) File.Delete(PathFor(name));
                        else if (pending is not null && name == notificationFile)
                        {
                            pending.Prepare(notificationPublication!.Value, before[notificationFile].Bytes, bytes);
                            pendingWritten = true;
                            pending.Publish(bytes);
                        }
                        else staged[name].Publish();
                    }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                    { throw new RuntimeConfigConflictException(); }
                    published.Push(name);
                }
                commit?.Invoke();
            }
            catch
            {
                foreach (var name in published)
                    if (pending is not null && name == notificationFile) pending.Publish(before[name].Bytes);
                    else if (before.TryGetValue(name, out var original)) AtomicFile.Write(_instance.RuntimeRoot, PathFor(name), original.Bytes);
                    else File.Delete(PathFor(name));
                if (pendingWritten) pending!.Complete();
                throw;
            }
            finally
            {
                foreach (var file in staged.Values) file.Dispose();
            }
            if (pendingWritten) pending!.Complete();
            _current = Inspect(out _);
            Changed?.Invoke();
            return _current;
        }
    }

    private RuntimeConfigSnapshot Inspect(out Dictionary<string, Content> contents)
    {
        contents = new(StringComparer.Ordinal);
        var errors = new List<RuntimeConfigDiagnostic>();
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
        var documentVersion = Fingerprint(contents);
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
        var version = Fingerprint(contents);
        return documents with { Revision = version, Diagnostics = errors.ToArray(), JudgementSources = judgement,
            Hashes = contents.ToDictionary(pair => pair.Key, pair => pair.Value.Fingerprint.XxHash64, StringComparer.Ordinal) };
    }

    private static string Fingerprint(Dictionary<string, Content> contents)
    {
        var signature = string.Join('|', contents.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => FormattableString.Invariant(
            $"{pair.Key}:{pair.Value.Fingerprint.Length}:{pair.Value.Fingerprint.XxHash64:x16}")));
        return ConfigFingerprint.Hash(System.Text.Encoding.UTF8.GetBytes(signature)).ToString("x16");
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

    private static Content? ReadFile(string path, int limit)
    {
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length > limit) throw new IOException("config_file_too_large");
            var bytes = new byte[input.Length];
            input.ReadExactly(bytes);
            return new(bytes, new(bytes.Length, ConfigFingerprint.Hash(bytes)));
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static int Limit(string name) => IsJudgementTarget(name) ? JudgementDocument.MaximumBytes : StrictJson.MaximumBytes;

    private static bool IsTarget(string name) => Names.Contains(name, StringComparer.Ordinal) || IsJudgementTarget(name);

    internal static bool IsJudgementTarget(string name) => name.StartsWith("judgements/", StringComparison.Ordinal) &&
        JudgementDocument.IsFileName(name[11..]);

    private string PathFor(string file) => PathGuard.Resolve(_instance.RuntimeRoot, file.StartsWith("judgements/", StringComparison.Ordinal)
        ? Path.Combine(new RuntimeLayout(_instance).Judgements, file[11..]) : Path.Combine(new RuntimeLayout(_instance).Config, file));
    private void OnChange(object sender, FileSystemEventArgs change) => MarkChanged();

    private void MarkChanged()
    {
        Interlocked.Exchange(ref _dirty, 1);
        Changed?.Invoke();
    }
    public void Dispose()
    {
        _judgementWatcher?.Dispose();
        _configWatcher?.Dispose();
    }
}
