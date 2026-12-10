using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;
using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace NexusPipeline.Platform.Configuration;

public sealed record BindingEditorSelection(Guid SessionId, Guid BindingId, long ExpectedBindingRevision,
    long ExpectedScriptRevision, string? CandidateId)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DraftBindingIdentity? Draft { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Guid? DraftCandidateId { get; init; }
}
public sealed record BindingEditorOpen(ConfigurationEditStatus? Session, IReadOnlyList<BindingEditorOption> Options, string? Issue, bool CanResume);

public sealed record BindingEditorOption(string Id, string Title);
public sealed record BindingEditorInspection(string? Issue, IReadOnlyList<BindingEditorOption> Options);

public sealed partial class NativeConfigEditorSession
{
    internal BindingEditorOpen? ReadBindingOpen(string subject, BindingEditorSelection selection)
    {
        if (BindingCommandInFlight(selection.SessionId)) return null;
        var status = ReadAcceptedSource(selection.SessionId, subject, SelectionDigest(selection), selection.Draft);
        if (status is null or { Phase: ConfigurationEditPhase.Prepared }) return null;
        if ((status.ExpectedBindingRevision != selection.ExpectedBindingRevision && selection.Draft is null) ||
            status.Resources.Any(item => item.Address.BindingId != selection.BindingId))
            throw new NexusPipeline.Core.Operations.OperationConflictException();
        return status.Phase == ConfigurationEditPhase.Editing
            ? new(status, [], null, CanResumeBinding(status.SessionId))
            : new(null, [], "configuration_editor_open_interrupted", false);
    }

    private static string SelectionDigest(BindingEditorSelection selection) =>
        Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(selection, null)));

    internal async Task<BindingEditorOpen> OpenBindingAsync(ScriptSourceService sources, string subject, BindingEditorSelection selection, Action current,
        CancellationToken cancellation)
    {
        current();
        var digest = SelectionDigest(selection);
        if (ReadAcceptedSource(selection.SessionId, subject, digest, selection.Draft) is { } replay)
            return new(replay, [], null, CanResumeBinding(replay.SessionId));
        if (selection.CandidateId is null && ReadActiveBinding(selection.BindingId, subject, selection.Draft) is { } active)
            return new(active, [], null, CanResumeBinding(active.SessionId));
        if (_resources.ReadConfigurationRecovery(selection.BindingId) is { } recoveryIssue)
            return new(null, [], recoveryIssue, false);
        using var definitions = _resources.TryAcquire(Guid.NewGuid(), [new("automation:definitions", ResourceClaimMode.Reference),
            new("runtime:payloads", ResourceClaimMode.Reference)]).Lease ?? throw new ConfigurationException("configuration_resource_conflict");
        var baseline = _editProfiles.ReadCurrentRevisions(selection.BindingId);
        var catalog = new AutomationDefinitionStore(_database).Read();
        var binding = selection.Draft is { } draft ? DraftBindingOwner.Resolve(catalog, selection.BindingId, draft) :
            catalog.Bindings.SingleOrDefault(item => item.Id == selection.BindingId)
                ?? throw new ConfigurationException("configuration_binding_missing");
        var script = catalog.Scripts.Single(item => item.Id == binding.ScriptId);
        if (selection.ExpectedBindingRevision != (selection.Draft is null ? binding.Revision : 0) ||
            script.Revision != selection.ExpectedScriptRevision)
            throw new ConfigurationException("configuration_binding_revision_conflict");
        var prior = selection.DraftCandidateId is { } id ? Drafts.ReadNative(id, subject, binding.Id,
            selection.Draft ?? throw new ConfigurationException("configuration_draft_missing")) : null;
        if (_instanceLease.IsSimulation)
        {
            current(); cancellation.ThrowIfCancellationRequested();
            return new(await BeginSimulationAsync(subject, selection.SessionId, digest, binding, script, selection.Draft, prior), [], null, false);
        }
        var root = catalog.Roots.Single(item => item.Id == script.RootId);
        if (script.Kind == AutomationKind.Generic)
            return new(await BeginBindingAsync(subject, selection, catalog, binding, script, digest, prior), [], null, false);
        if (prior is not null)
        {
            var source = prior.Changes.Single(change => change.Address.ResourceId == BindingConfigurationSource.ResourceId);
            binding = BindingConfigurationSource.Apply(new(_instance, _contracts), binding, script, source.Tree);
        }
        var extensionId = script.ExtensionId ?? throw new ConfigurationException("configuration_edit_adapter_unavailable");
        var (revision, exclusiveInUserSession) = sources.ReadEditorPolicy(extensionId);
        var discovered = await sources.UseAsync(Guid.NewGuid(), extensionId, revision, root.Path, current,
            cancellation, (result, _) => result, edit: true, owner: null);
        if (discovered.Editor is not { } editor) return new(null, [], "configuration_editor_program_required", false);
        var rows = discovered.Candidates!;
        var saved = ReadSaved(binding, script, baseline, selection.Draft is not null, prior);
        var (candidate, choices) = Choose(rows, binding, script, saved, selection.CandidateId);
        if (binding.Source is null && candidate is null)
        {
            if (choices.Count > 1) return new(null, choices.Select(row => new BindingEditorOption(row.CandidateId, row.Title)).ToArray(), null, false);
            if (saved.Count == 0)
            {
                if (discovered.Diagnostics!.FirstOrDefault() is { } issue) return new(null, [], issue, false);
                if (!editor.CanCreate) return new(null, [], "configuration_editor_existing_profile_required", false);
            }
        }
        if (binding.Source is { } existingSource && saved.Count != existingSource.ConfigurationPaths.Length)
            throw new ConfigurationException("configuration_required");
        var scopes = Targets(binding, script, root, editor);
        var owner = new BindingWorkspace(selection.SessionId, binding, script, root, editor, revision, rows, candidate,
            binding.Source, binding.Source is not null || candidate is null ? saved : saved.Where(item => candidate.Resources.Any(resource =>
                resource.Path.Equals(item.Key, StringComparison.OrdinalIgnoreCase))).ToDictionary(StringComparer.OrdinalIgnoreCase),
            scopes, sources, baseline, _instance, _contracts, this);
        var command = EditorCommand(root, editor.Executable, editor.Arguments.ToImmutableArray(),
            editor.ExclusiveProgram, exclusiveInUserSession);
        current(); cancellation.ThrowIfCancellationRequested();
        var status = await BeginBindingAsync(selection.SessionId, subject,
            new(binding.Revision, scopes) { Editor = command, SourceRequestDigest = digest, DraftBinding = selection.Draft }, owner);
        return new(status, [], null, false);
    }

    private Dictionary<string, ConfigurationRevision> ReadSaved(AutomationBinding binding, AutomationScript script,
        IReadOnlyDictionary<string, long> baseline, bool unpublished, ConfigurationRevisionBatch? prior)
    {
        var resolved = BindingScriptSource.Resolve(script, binding);
        var saved = new Dictionary<string, ConfigurationRevision>(StringComparer.OrdinalIgnoreCase);
        foreach (var resource in resolved.AdapterResources)
        {
            var address = new ConfigurationAddress(binding.Id, resource.ResourceId);
            var change = prior?.Changes.SingleOrDefault(item => item.Address == address);
            var snapshot = unpublished ? null : _editProfiles.Read(address);
            if (change is not null)
                snapshot = new(address, change.ExpectedRevision, binding.UserId, binding.ScriptId, change.Contract, change.Tree);
            if ((snapshot?.Revision ?? 0) != baseline.GetValueOrDefault(resource.ResourceId))
                throw new ConfigurationException("configuration_revision_conflict");
            if (snapshot is null) continue;
            ConfigurationRevisionPolicy.RequireCurrentContract(snapshot, AdapterConfigurationPolicy.Contract(resolved, resource));
            if (change is null) _editProfiles.FreezeProfileContent(snapshot, default);
            var path = resolved.ConfigurationPaths[resource.DeclarationIndex];
            if (path.RootId != script.RootId || resource.RelativePath.Length != 0)
                throw new ConfigurationException("configuration_source_resources_unbound");
            saved.Add(path.RelativePath, snapshot);
        }
        return saved;
    }

    private static (ScriptSourceCandidate? Selected, IReadOnlyList<ScriptSourceCandidate> Choices) Choose(
        IReadOnlyList<ScriptSourceCandidate> rows, AutomationBinding binding,
        AutomationScript script, IReadOnlyDictionary<string, ConfigurationRevision> saved, string? requested)
    {
        if (binding.Source is { } source)
        {
            if (requested is not null) throw new ConfigurationException("configuration_source_already_bound");
            return (rows.SingleOrDefault(row => row.CandidateId == source.CandidateId ||
                source.CandidateId.EndsWith(":" + row.CandidateId, StringComparison.Ordinal)), []);
        }
        if (requested is not null) return (rows.SingleOrDefault(row => row.CandidateId == requested)
            ?? throw new ConfigurationException("configuration_source_candidate_missing"), []);
        var matches = saved.Count == 0 ? rows : rows.Where(row => row.Arguments.SequenceEqual(script.Arguments) &&
            saved.Keys.All(path => row.Resources.Any(resource => resource.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))).ToArray();
        return (matches.Count == 1 ? matches[0] : null, matches);
    }

    private static ImmutableArray<ConfigurationTarget> Targets(AutomationBinding binding, AutomationScript script,
        AutomationRoot root, ScriptSourceEditor editor)
    {
        var executable = ResolveEditorPath(root, editor.Executable);
        var paths = editor.Scopes.Select(path =>
        {
            var target = ResolveEditorPath(root, path);
            while (!Directory.Exists(Path.GetDirectoryName(target)!)) target = Path.GetDirectoryName(target)!;
            if (target.Equals(root.Path, StringComparison.OrdinalIgnoreCase) ||
                WithinEditorScope(target.Replace('\\', '/'), executable.Replace('\\', '/')))
                throw new ConfigurationException("configuration_edit_target_invalid");
            return ConfigurationTargetPaths.Canonical(target);
        }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var scopes = paths.Where(path => !paths.Any(other => other != path &&
            WithinEditorScope(other.Replace('\\', '/'), path.Replace('\\', '/')))).ToArray();
        return scopes.Select(path =>
        {
            var relative = Path.GetRelativePath(root.Path, path).Replace('\\', '/');
            var id = "$editor:" + Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(relative)));
            return new ConfigurationTarget(new(binding.Id, id), 0, BindingConfigurationSource.Contract(script), path)
            { WritePolicy = new([""], [FileObjectKind.Missing, FileObjectKind.File, FileObjectKind.Directory]) };
        }).ToImmutableArray();
    }

    private sealed class BindingWorkspace(
        Guid sessionId, AutomationBinding binding, AutomationScript script, AutomationRoot root,
        ScriptSourceEditor editor, long installedRevision, IReadOnlyList<ScriptSourceCandidate> originals,
        ScriptSourceCandidate? initial, BindingScriptSource? savedSource, IReadOnlyDictionary<string, ConfigurationRevision> saved,
        IReadOnlyList<ConfigurationTarget> targets, ScriptSourceService sources, IReadOnlyDictionary<string, long> baseline,
        RuntimeInstance instance, ContractReader contracts, NativeConfigEditorSession controller)
    {
        private readonly RuntimePayloadStore _blobs = new(instance, contracts);
        internal string? InitialId => initial?.CandidateId ?? savedSource?.CandidateId;

        internal BindingWorkspace ForSession(Guid id) => new(id, binding, script, root, editor, installedRevision, originals,
            initial, savedSource, saved, targets, sources, baseline, instance, contracts, controller);

        internal FileTreeSnapshot Prepare(ConfigurationTarget target, FileTreeSnapshot before)
        {
            var scope = Portable(target.TargetPath);
            var selected = SelectedResources();
            var keep = selected.Keys.Concat(saved.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var tree = before;
            var siblings = originals.Where(row => row.CandidateId != initial?.CandidateId);
            var isolation = siblings.Select(row => row.IsolationPath).OfType<string>()
                .Where(path => !keep.Any(selectedPath => WithinEditorScope(path, selectedPath)));
            foreach (var path in siblings.SelectMany(row => row.Resources).Select(row => row.Path).Concat(isolation)
                .Where(path => WithinEditorScope(scope, path) && !keep.Contains(path)).Distinct(StringComparer.OrdinalIgnoreCase))
                tree = RemoveEditorEntry(tree, EditorRelative(scope, path));
            foreach (var path in keep.Where(path => WithinEditorScope(scope, path)))
            {
                var relative = EditorRelative(scope, path);
                var file = saved.TryGetValue(path, out var snapshot) ? EditorFile(snapshot.Tree, "") : EditorFile(tree, relative);
                if (initial?.Instance is { } profile && path == initial.Resources[0].Path)
                    file = SelectEditorInstance(_blobs, file, profile);
                if (selected.TryGetValue(path, out var resourceId)) file = Transform(file, resourceId, snapshot?.Revision ?? 0, "editPrepare");
                tree = SetEditorFile(tree, relative, file);
            }
            return tree;
        }

        private Dictionary<string, string> SelectedResources()
        {
            if (savedSource is null && initial is not null)
                return initial.Resources.ToDictionary(resource => resource.Path, resource => resource.ResourceId, StringComparer.OrdinalIgnoreCase);
            var resolved = BindingScriptSource.Resolve(script, binding);
            return resolved.AdapterResources.Select(resource => (Path: resolved.ConfigurationPaths[resource.DeclarationIndex].RelativePath, resource.ResourceId))
                .Where(resource => savedSource is not null || saved.ContainsKey(resource.Path))
                .ToDictionary(resource => resource.Path, resource => resource.ResourceId, StringComparer.OrdinalIgnoreCase);
        }

        internal async Task<ScriptSource> DiscoverAsync(ResourceOperationLease lease, Action requireCurrent)
        {
            var result = await sources.UseAsync(Guid.NewGuid(), script.ExtensionId!, installedRevision, root.Path, requireCurrent,
                default, (response, _) => response, edit: true, owner: lease);
            if (result.Editor is not { } current || current.Executable != editor.Executable ||
                current.ExclusiveProgram != editor.ExclusiveProgram || !current.Arguments.SequenceEqual(editor.Arguments) ||
                !current.Scopes.SequenceEqual(editor.Scopes))
                throw new ConfigurationException("configuration_editor_declaration_changed");
            return result;
        }

        internal static BindingEditorInspection Inspect(ScriptSource result)
        {
            var options = result.Candidates!.Select(item => new BindingEditorOption(item.CandidateId, item.Title)).ToArray();
            var issue = options.Length > 1 ? "configuration_editor_multiple_profiles" :
                result.Diagnostics!.FirstOrDefault() ?? (options.Length == 0 ? "configuration_editor_profile_required" : null);
            return new(issue, options);
        }

        internal bool RunIdentityIsUnique(ScriptSourceCandidate candidate) => candidate.RunIdentity is not { } identity ||
            originals.All(original => original.RunIdentity != identity || original.CandidateId == candidate.CandidateId);

        internal ConfigurationRevisionBatch Publication(ScriptSourceCandidate candidate, ConfigurationEditCompletion captured)
        {
            var declarations = candidate.Resources.Select((resource, index) => Declaration(script, resource, index)).ToImmutableArray();
            var next = new BindingScriptSource(candidate.CandidateId, script.RootId, new(script.RootId, candidate.Executable),
                candidate.Arguments.ToImmutableArray(), candidate.Resources.Select(resource => new AutomationPath(script.RootId, resource.Path)).ToImmutableArray(),
                candidate.LogPaths.Select(path => new AutomationPath(script.RootId, path)).ToImmutableArray()) { AdapterResources = declarations };
            var resolved = BindingScriptSource.Resolve(script, binding with { Source = next });
            var validation = new ConfigurationContentValidation(_blobs);
            var changes = ImmutableArray.CreateBuilder<ConfigurationRevisionChange>();
            foreach (var declaration in declarations)
            {
                var path = resolved.ConfigurationPaths[declaration.DeclarationIndex].RelativePath;
                var target = targets.Single(item => WithinEditorScope(Portable(item.TargetPath), path));
                var scope = captured.Batch.Changes.Single(change => change.Address == target.Address).Tree;
                var file = EditorFile(scope, EditorRelative(Portable(target.TargetPath), path));
                if (candidate.Instance is { } profile) file = SelectEditorInstance(_blobs, file, profile);
                var address = new ConfigurationAddress(binding.Id, declaration.ResourceId);
                var revision = baseline.GetValueOrDefault(declaration.ResourceId);
                file = Transform(file, declaration.ResourceId, revision, "editCommit");
                validation.Require(sessionId, address, revision, new([""], [FileObjectKind.File])
                    { Documents = [new("", declaration.Syntax, true)] }, file);
                changes.Add(new(address, revision, binding.Revision, AdapterConfigurationPolicy.Contract(resolved, declaration),
                    file, ConfigurationUpdateKind.Manual));
            }
            var sourceRevision = baseline.GetValueOrDefault(BindingConfigurationSource.ResourceId);
            changes.Add(BindingConfigurationSource.Change(instance, contracts, binding, script, next, null, sourceRevision));
            return new(changes.ToImmutable());
        }

        private FileTreeSnapshot Transform(FileTreeSnapshot file, string id, long revision, string purpose)
        {
            var existing = script.AdapterResources.SingleOrDefault(item => item.ResourceId == id);
            var access = existing?.Access ?? DefaultAccess;
            var rule = controller.BindAdapter(script.ExtensionId!, id, "", access, editor.Arguments);
            return rule is null ? file : controller.ApplyAdapter(sessionId, new(binding.Id, id), revision, file, rule, purpose);
        }

        private static AutomationAdapterResource Declaration(AutomationScript script, ScriptSourceResource resource, int index)
        {
            var syntax = Enum.Parse<ConfigurationSyntax>(resource.Syntax, true);
            var template = script.AdapterResources.SingleOrDefault(item => item.ResourceId == resource.ResourceId)
                ?? script.AdapterResources.SingleOrDefault(item => item.ResourceId.Split(':')[0] == resource.ResourceId.Split(':')[0] &&
                    item.ResourceId.Contains(':') && resource.ResourceId.Contains(':'));
            if (template is null) return new(resource.ResourceId, index, "", 1, syntax, DefaultAccess);
            if (template.RelativePath != "" || template.Syntax != syntax)
                throw new ConfigurationException("configuration_source_resources_unbound");
            return template with { ResourceId = resource.ResourceId, DeclarationIndex = index };
        }

        private string Portable(string path) => Path.GetRelativePath(root.Path, path).Replace('\\', '/');
        private static readonly ConfigurationDocumentAccess DefaultAccess = new([new(new([]), true)], [new(new([]), true)], []);
    }

    private static readonly FileTreeSnapshot Missing = new(FileObjectKind.Missing, []);

    private static bool WithinEditorScope(string parent, string path) => parent.Equals(path, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase);

    private static string EditorRelative(string parent, string path) => parent.Length == path.Length ? "" : path[(parent.Length + 1)..];

    private static FileTreeSnapshot EditorFile(FileTreeSnapshot tree, string relative)
    {
        var entry = tree.Entries.SingleOrDefault(item => item.RelativePath.Equals(relative, StringComparison.OrdinalIgnoreCase));
        if (entry?.Kind != FileObjectKind.File) throw new ConfigurationException("configuration_edit_required_document_missing");
        return new(FileObjectKind.File, [entry with { RelativePath = "" }]);
    }

    private static FileTreeSnapshot RemoveEditorEntry(FileTreeSnapshot tree, string relative)
    {
        if (relative.Length == 0) return Missing;
        return tree with { Entries = tree.Entries.Where(item => !WithinEditorScope(relative, item.RelativePath)).ToArray() };
    }

    private static FileTreeSnapshot SetEditorFile(FileTreeSnapshot tree, string relative, FileTreeSnapshot file)
    {
        if (relative.Length == 0) return file;
        if (tree.Shape == FileObjectKind.File || file.Shape != FileObjectKind.File)
            throw new ConfigurationException("configuration_edit_document_shape_invalid");
        var entries = RemoveEditorEntry(tree, relative).Entries.ToList();
        entries.Add(file.Entries.Single() with { RelativePath = relative });
        var directory = relative;
        while (directory.Length != 0)
        {
            var slash = directory.LastIndexOf('/');
            directory = slash < 0 ? "" : directory[..slash];
            var entry = entries.SingleOrDefault(item => item.RelativePath.Equals(directory, StringComparison.OrdinalIgnoreCase));
            if (entry is null) entries.Add(new(directory, FileObjectKind.Directory, 0, null));
            else if (entry.Kind != FileObjectKind.Directory) throw new ConfigurationException("configuration_edit_document_shape_invalid");
        }
        return FileTreePolicy.Freeze(new(FileObjectKind.Directory, entries));
    }

    private static FileTreeSnapshot SelectEditorInstance(RuntimePayloadStore blobs, FileTreeSnapshot file, ScriptSourceInstance instance)
    {
        var entry = file.Entries.Single();
        if (entry.SizeBytes > StrictJson.MaximumBytes) throw new ConfigurationException("configuration_document_limit");
        using var source = blobs.OpenVerified(new($"blobs/content/{entry.Sha256}.bin", entry.SizeBytes, entry.Sha256!));
        var bytes = new byte[checked((int)source.Length)];
        try
        {
            source.ReadExactly(bytes);
            using var parsed = StrictJson.Parse(bytes);
            var document = JsonNode.Parse(parsed.RootElement.GetRawText()) as JsonObject;
            if (document?[instance.Collection] is not JsonArray rows)
                throw new ConfigurationException("configuration_editor_instance_invalid");
            var selected = rows.OfType<JsonObject>().Where(row => row[instance.Identity] is JsonValue value &&
                value.TryGetValue<string>(out var id) && id == instance.Value).ToArray();
            if (selected.Length != 1) throw new ConfigurationException("configuration_editor_instance_invalid");
            document[instance.Collection] = new JsonArray(selected[0].DeepClone());
            SetSelection(document, instance);
            var content = blobs.PersistContent(BoundedJson.Serialize(document, null), default);
            return new(FileObjectKind.File, [new("", FileObjectKind.File, content.SizeBytes, content.Sha256)]);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void SetSelection(JsonObject document, ScriptSourceInstance instance)
    {
        var parent = document;
        foreach (var key in instance.Selection.SkipLast(1))
        {
            if (parent[key] is null) parent[key] = new JsonObject();
            parent = parent[key] as JsonObject ?? throw new ConfigurationException("configuration_editor_instance_invalid");
        }
        parent[instance.Selection[^1]] = instance.Value;
    }
}
