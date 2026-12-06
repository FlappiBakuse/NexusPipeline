using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Automation;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Automation;

internal sealed class AutomationConfigurationUnavailable(string message) : IOException(message);

internal sealed class AutomationConfigStore(RuntimeInstance instance, RuntimeConfigStore config, ProfileSnapshots profiles)
{
    internal static readonly string[] Files = ["roots.json", "accounts.json", "scripts.json", "bindings.json", "queues.json", "schedules.json", "emulators.json"];
    private readonly RuntimeLayout _layout = new(instance);
    private readonly ConditionalWeakTable<SqliteTransaction, Publication> _publishing = new();

    internal sealed record Snapshot(RuntimeConfigSnapshot Storage, AutomationCatalog Catalog, ImmutableArray<ScriptDocument> Scripts);
    internal sealed record Definitions(AutomationCatalog Catalog, ImmutableArray<ScriptDocument> Scripts);
    internal sealed record EmulatorDocument(ImmutableArray<EmulatorGroup> EmulatorGroups,
        ImmutableArray<ManagedEmulatorInstance> EmulatorInstances, ImmutableArray<string> RemovedEmulatorKeys)
    {
        internal static EmulatorDocument Empty { get; } = new([], [], []);
        internal static EmulatorDocument From(AutomationCatalog value) => new(value.EmulatorGroups, value.EmulatorInstances, value.RemovedEmulatorKeys);
    }
    private sealed record Publication(Snapshot Before, Dictionary<string, byte[]?> Changes)
    {
        internal required AutomationCatalog Catalog { get; set; }
    }

    internal sealed record ScriptDocument(Guid Id, long Revision, string Name, AutomationKind Kind, Guid RootId, string? ExtensionId,
        AutomationPath Executable, ImmutableArray<string> Arguments, ImmutableArray<AutomationPath> ConfigurationPaths,
        ImmutableArray<AutomationPath> LogPaths, AutomationLimits Limits, JudgementDocument Judgement, int Order,
        NexusPipeline.Core.Automation.AutomationTarget? Target, ImmutableArray<AutomationAdapterResource> AdapterResources, bool UpdateConfigurationAtFinish)
    {
        internal AutomationScript ToScript(AutomationJudgement judgement) => new(Id, Revision, Name, Kind, RootId, ExtensionId,
            Executable, Arguments, ConfigurationPaths, LogPaths, Limits, judgement)
        {
            Order = Order, Target = Target, AdapterResources = AdapterResources, UpdateConfigurationAtFinish = UpdateConfigurationAtFinish
        };

        internal static ScriptDocument From(AutomationScript script, string? judgementPath) => new(script.Id, script.Revision, script.Name,
            script.Kind, script.RootId, script.ExtensionId, script.Executable, script.Arguments, script.ConfigurationPaths, script.LogPaths,
            script.Limits, new(script.Judgement.Language, script.Judgement.SuccessKeywords, script.Judgement.FailureKeywords, judgementPath),
            script.Order, script.Target, script.AdapterResources, script.UpdateConfigurationAtFinish);
    }

    internal void PrepareInside(SqliteConnection connection, SqliteTransaction transaction, Snapshot before, AutomationCatalog next)
    {
        var changes = EncodeChanges(before, next);
        var publication = new Publication(before, changes) { Catalog = next };
        _publishing.Add(transaction, publication);
        SaveCursor(connection, transaction, publication);
        var remaining = next.Bindings.Select(item => item.Id).ToHashSet();
        foreach (var binding in before.Catalog.Bindings.Where(item => !remaining.Contains(item.Id)))
        {
            profiles.RetireBinding(connection, transaction, binding.Id);
            using var retire = DatabaseConnections.Command(connection, transaction,
                "DELETE FROM main.configuration_current WHERE binding_id=$0;", binding.Id.ToString("D"));
            retire.ExecuteNonQuery();
        }
        if (changes.Count != 0)
            config.PrepareInside(connection, transaction, before.Storage.Revision, changes, static () => new AutomationConflictException(), default);
    }

    internal void SetBindingSource(SqliteConnection connection, SqliteTransaction transaction, Guid id, BindingScriptSource source)
    {
        if (!_publishing.TryGetValue(transaction, out var publication))
        {
            var before = Read(connection, transaction);
            PrepareInside(connection, transaction, before, WithSource(before.Catalog, id, source) with
                { Revision = checked(before.Catalog.Revision + 1) });
            return;
        }
        var hadChanges = publication.Changes.Count != 0;
        publication.Catalog = WithSource(publication.Catalog, id, source);
        var bindings = EncodeDefinitions(publication.Catalog.Bindings);
        publication.Changes["bindings.json"] = bindings;
        SaveCursor(connection, transaction, publication);
        if (hadChanges) RuntimeConfigStore.UpdatePreparedBindingDocument(transaction, bindings);
        else
            config.PrepareInside(connection, transaction, publication.Before.Storage.Revision, publication.Changes,
                static () => new AutomationConflictException(), default);
    }

    private static AutomationCatalog WithSource(AutomationCatalog catalog, Guid id, BindingScriptSource source)
    {
        var binding = catalog.Bindings.SingleOrDefault(item => item.Id == id) ?? throw new IOException("configuration_binding_source_missing");
        var next = binding with { Source = source };
        _ = BindingScriptSource.Resolve(catalog.Scripts.Single(item => item.Id == binding.ScriptId), next);
        return catalog with { Bindings = catalog.Bindings.Replace(binding, next) };
    }

    private static void SaveCursor(SqliteConnection connection, SqliteTransaction transaction, Publication publication)
    {
        var hashes = publication.Before.Storage.Hashes.ToDictionary();
        foreach (var (name, bytes) in publication.Changes)
        {
            if (bytes is null) hashes.Remove(name);
            else hashes[name] = ConfigFingerprint.Hash(bytes);
        }
        using var revision = DatabaseConnections.Command(connection, transaction,
            "UPDATE main.automation_catalog_state SET revision=$0,config_fingerprint=$1 WHERE singleton=1;",
            publication.Catalog.Revision, Fingerprint(hashes, publication.Catalog).ToString("x16", CultureInfo.InvariantCulture));
        if (revision.ExecuteNonQuery() != 1) throw new IOException("automation_catalog_revision_missing");
    }

    internal Snapshot Read(SqliteConnection connection, SqliteTransaction? transaction)
    {
        var storage = ReadDocuments();
        var definitions = storage.Automation!;
        var sources = definitions.Scripts.Where(item => item.Judgement.JudgementScriptPath is not null)
            .ToDictionary(item => item.Id, item => storage.JudgementSources[item.Judgement.JudgementScriptPath!]);
        var catalog = definitions.Catalog with
        {
            Revision = ReadRevision(connection, transaction, storage, definitions.Catalog),
            Scripts = definitions.Catalog.Scripts.Select(item => item with
                { Judgement = item.Judgement with { Script = sources.GetValueOrDefault(item.Id) } }).ToImmutableArray()
        };
        return new(storage, catalog, definitions.Scripts);
    }

    internal AutomationBinding? FindBinding(Guid id, SqliteTransaction? transaction) =>
        (transaction is not null && _publishing.TryGetValue(transaction, out var publishing) ? publishing.Catalog.Bindings : ReadBindings())
        .FirstOrDefault(item => item.Id == id);

    internal AutomationCatalog ReadPublication(SqliteConnection connection, SqliteTransaction transaction) =>
        _publishing.TryGetValue(transaction, out var publication) ? publication.Catalog : Read(connection, transaction).Catalog;

    internal ImmutableArray<AutomationBinding> ReadBindings() => ReadDocuments().Automation!.Catalog.Bindings;

    internal long ReadRevision(SqliteConnection connection, SqliteTransaction? transaction)
    {
        var storage = ReadDocuments();
        return ReadRevision(connection, transaction, storage, storage.Automation!.Catalog);
    }

    internal int ReadQueueCount() => config.Read(true).Files.TryGetValue("queues.json", out var queues) ? queues.GetArrayLength() : 0;

    private RuntimeConfigSnapshot ReadDocuments()
    {
        var storage = config.Read(true);
        var invalid = storage.Diagnostics.FirstOrDefault(item => item.FileName == RuntimeConfigStore.PendingFile ||
            Files.Contains(item.FileName));
        if (invalid is not null) throw new AutomationConfigurationUnavailable($"automation_config_invalid:{invalid.FileName}:{invalid.Line}:{invalid.Code}");
        if (storage.Automation is null) throw new AutomationConfigurationUnavailable("automation_config_invalid");
        return storage;
    }

    internal static Definitions DecodeDocuments(IReadOnlyDictionary<string, JsonElement> files, NotificationConfigDocument? notifications)
    {
        var scripts = Rows<ScriptDocument>(files["scripts.json"]);
        if (scripts.Where(item => item.Judgement?.JudgementScriptPath is not null)
            .GroupBy(item => item.Judgement.JudgementScriptPath, StringComparer.OrdinalIgnoreCase).Any(group => group.Count() > 1))
            throw new JsonException("automation_judgement_path_duplicate");
        var catalog = ReadCatalog(files, scripts, item =>
        {
            var judgement = item.Judgement;
            if (judgement is null || !judgement.ValidPath(item.Id)) throw new JsonException("automation_judgement_path_invalid");
            return new(judgement.Language, judgement.SuccessKeywords, judgement.FailureKeywords, null);
        });
        var emulators = files["emulators.json"].Deserialize<EmulatorDocument>(AutomationRoutingDocument.DefinitionsJson)
            ?? throw new JsonException("emulator_document_invalid");
        if (emulators.EmulatorGroups.IsDefault || emulators.EmulatorInstances.IsDefault || emulators.RemovedEmulatorKeys.IsDefault)
            throw new JsonException("emulator_document_invalid");
        catalog = catalog with { EmulatorGroups = emulators.EmulatorGroups, EmulatorInstances = emulators.EmulatorInstances,
            RemovedEmulatorKeys = emulators.RemovedEmulatorKeys };
        if (notifications is not null) catalog = AutomationRoutingDocument.Apply(catalog, notifications);
        AutomationCatalogPolicy.Validate(catalog, requireJudgementSource: false);
        foreach (var user in catalog.Users) _ = UserAvatar.Require(user.Avatar);
        foreach (var binding in catalog.Bindings)
            if (binding.Source is not null)
                _ = BindingScriptSource.Resolve(catalog.Scripts.Single(script => script.Id == binding.ScriptId), binding);
        return new(catalog, scripts);
    }

    private static AutomationCatalog ReadCatalog(IReadOnlyDictionary<string, JsonElement> files, ImmutableArray<ScriptDocument> scripts,
        Func<ScriptDocument, AutomationJudgement> judgement) => new(0, Rows<AutomationRoot>(files["roots.json"]).OrderBy(item => item.Id).ToImmutableArray(),
        scripts.Select(item => item.ToScript(judgement(item))).OrderBy(item => item.Order).ThenBy(item => item.Id).ToImmutableArray(),
        Rows<AutomationUser>(files["accounts.json"]).OrderBy(item => item.Order).ThenBy(item => item.Id).ToImmutableArray(),
        Rows<AutomationBinding>(files["bindings.json"]).OrderBy(item => item.Id).ToImmutableArray(),
        Rows<AutomationQueue>(files["queues.json"]).OrderBy(item => item.Order).ThenBy(item => item.Id).ToImmutableArray(),
        Rows<AutomationSchedule>(files["schedules.json"]).OrderBy(item => item.Order).ThenBy(item => item.Id).ToImmutableArray());

    private static ImmutableArray<T> Rows<T>(JsonElement file) where T : class
    {
        var items = file.Deserialize<ImmutableArray<T>>(AutomationRoutingDocument.DefinitionsJson);
        if (items.IsDefault || items.Any(item => item is null)) throw new JsonException("automation_config_values_invalid");
        return items;
    }

    private static long ReadRevision(SqliteConnection connection, SqliteTransaction? transaction, RuntimeConfigSnapshot storage, AutomationCatalog catalog)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT revision,config_fingerprint FROM main.automation_catalog_state WHERE singleton=1;");
        using var row = command.ExecuteReader();
        if (!row.Read()) throw new IOException("automation_catalog_revision_missing");
        var fingerprint = Fingerprint(storage.Hashes, catalog);
        if (!row.IsDBNull(1) && row.GetString(1) == fingerprint.ToString("x16", CultureInfo.InvariantCulture)) return row.GetInt64(0);
        if (row.IsDBNull(1) && Files.Where(name => name != "emulators.json").All(name => storage.Files[name].GetArrayLength() == 0) &&
            catalog.EmulatorGroups.IsEmpty && catalog.EmulatorInstances.IsEmpty && catalog.RemovedEmulatorKeys.IsEmpty) return 0;
        return (1L << 51) | (long)(fingerprint & ((1UL << 51) - 1));
    }

    private static ulong Fingerprint(IReadOnlyDictionary<string, ulong> hashes, AutomationCatalog catalog)
    {
        var keys = Files.Concat(hashes.Keys.Where(RuntimeConfigStore.IsJudgementTarget).Order(StringComparer.Ordinal));
        var routes = ConfigFingerprint.Hash(RuntimeDocumentFile.Encode(AutomationRoutingDocument.Routes(catalog)));
        var keysAndRoutes = keys.Select(name => FormattableString.Invariant($"{name}:{hashes[name]:x16}"))
            .Append(FormattableString.Invariant($"routes:{routes:x16}"));
        return ConfigFingerprint.Hash(Encoding.UTF8.GetBytes(string.Join('|', keysAndRoutes)));
    }

    private Dictionary<string, byte[]?> EncodeChanges(Snapshot before, AutomationCatalog next)
    {
        var prior = before.Catalog;
        var changed = new Dictionary<string, byte[]?>(StringComparer.Ordinal);
        Write("roots.json", prior.Roots, next.Roots);
        Write("accounts.json", prior.Users, next.Users);
        Write("bindings.json", prior.Bindings, next.Bindings);
        Write("queues.json", prior.Queues, next.Queues);
        Write("schedules.json", prior.Schedules, next.Schedules);
        if (!prior.EmulatorGroups.SequenceEqual(next.EmulatorGroups) || !prior.EmulatorInstances.SequenceEqual(next.EmulatorInstances) ||
            !prior.RemovedEmulatorKeys.SequenceEqual(next.RemovedEmulatorKeys))
            changed.Add("emulators.json", RuntimeDocumentFile.Encode(EmulatorDocument.From(next)));
        var routes = AutomationRoutingDocument.Routes(next);
        if (!AutomationRoutingDocument.SameRoutes(AutomationRoutingDocument.Routes(prior), routes))
        {
            var notifications = NotificationConfigDocument.FromSnapshot(before.Storage);
            changed.Add(NotificationConfigDocument.FileName, RuntimeDocumentFile.Encode(notifications with { Routes = routes }));
        }
        if (!prior.Scripts.SequenceEqual(next.Scripts))
            changed.Add("scripts.json", RuntimeDocumentFile.Encode(PrepareJudgements(before, next.Scripts, changed)));
        return changed;

        void Write<T>(string name, ImmutableArray<T> original, ImmutableArray<T> values)
        {
            if (original.SequenceEqual(values)) return;
            var bytes = EncodeDefinitions(values);
            if (ConfigFingerprint.Hash(bytes) != before.Storage.Hashes[name]) changed.Add(name, bytes);
        }
    }

    private static byte[] EncodeDefinitions<T>(ImmutableArray<T> values) =>
        JsonSerializer.SerializeToUtf8Bytes(values, AutomationRoutingDocument.DefinitionsJson);

    private ScriptDocument[] PrepareJudgements(Snapshot before, ImmutableArray<AutomationScript> scripts, Dictionary<string, byte[]?> changed)
    {
        var priorPaths = before.Scripts.ToDictionary(item => item.Id, item => item.Judgement.JudgementScriptPath);
        var priorSources = before.Catalog.Scripts.ToDictionary(item => item.Id, item => item.Judgement.Script);
        var owners = priorPaths.Where(pair => pair.Value is not null).ToDictionary(pair => pair.Value!, pair => pair.Key, StringComparer.OrdinalIgnoreCase);
        var kept = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var next = new List<ScriptDocument>(scripts.Length);
        foreach (var script in scripts)
        {
            string? name = null;
            if (script.Judgement.Language != AutomationJudgementLanguage.Keywords)
            {
                var old = priorPaths.GetValueOrDefault(script.Id);
                name = JudgementDocument.FileName(script, fullId: false);
                if (Unavailable(name, script.Id)) name = JudgementDocument.FileName(script, fullId: true);
                if (Unavailable(name, script.Id)) throw new IOException("automation_judgement_path_occupied");
                if (StringComparer.OrdinalIgnoreCase.Equals(old, name)) name = old!;
                kept.Add(name);
                if (old != name || priorSources.GetValueOrDefault(script.Id) != script.Judgement.Script)
                    changed.Add("judgements/" + name, JudgementDocument.Encode(script.Judgement.Script!));
            }
            next.Add(ScriptDocument.From(script, name));
        }
        foreach (var name in owners.Keys.Where(name => !kept.Contains(name))) changed.Add("judgements/" + name, null);
        return [.. next];

        bool Unavailable(string name, Guid id) => kept.Contains(name) || (owners.TryGetValue(name, out var owner)
            ? owner != id : Path.Exists(PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(_layout.Judgements, name))));
    }
}
