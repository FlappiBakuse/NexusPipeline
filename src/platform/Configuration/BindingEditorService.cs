using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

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

[SupportedOSPlatform("windows")]
internal sealed class BindingEditorService(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
    ResourceLeaseManager resources, NativeConfigEditorSession controller, ScriptSourceService sources)
{
    private readonly ProfileSnapshotService.Revisions _revisions = new(instance, database, contracts);

    internal BindingEditorOpen? ReadOpen(string subject, BindingEditorSelection selection)
    {
        if (controller.BindingCommandInFlight(selection.SessionId)) return null;
        var status = controller.ReadAcceptedSource(selection.SessionId, subject, SelectionDigest(selection), selection.Draft);
        if (status is null or { Phase: ConfigurationEditPhase.Prepared }) return null;
        if ((status.ExpectedBindingRevision != selection.ExpectedBindingRevision && selection.Draft is null) ||
            status.Resources.Any(item => item.Address.BindingId != selection.BindingId))
            throw new NexusPipeline.Core.Operations.OperationConflictException();
        return status.Phase == ConfigurationEditPhase.Editing
            ? new(status, [], null, controller.CanResumeBinding(status.SessionId))
            : new(null, [], "configuration_editor_open_interrupted", false);
    }

    private static string SelectionDigest(BindingEditorSelection selection) =>
        Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(selection, null)));

    internal async Task<BindingEditorOpen> OpenAsync(string subject, BindingEditorSelection selection, Action current,
        CancellationToken cancellation)
    {
        current();
        var digest = SelectionDigest(selection);
        if (controller.ReadAcceptedSource(selection.SessionId, subject, digest, selection.Draft) is { } replay)
            return new(replay, [], null, controller.CanResumeBinding(replay.SessionId));
        if (selection.CandidateId is null && controller.ReadActiveBinding(selection.BindingId, subject, selection.Draft) is { } active)
            return new(active, [], null, controller.CanResumeBinding(active.SessionId));
        if (resources.ReadConfigurationRecovery(selection.BindingId) is { } recoveryIssue)
            return new(null, [], recoveryIssue, false);
        using var definitions = resources.TryAcquire(Guid.NewGuid(), [new("automation:definitions", ResourceClaimMode.Reference),
            new("runtime:payloads", ResourceClaimMode.Reference)]).Lease ?? throw new ConfigurationException("configuration_resource_conflict");
        var baseline = _revisions.ReadCurrentRevisions(selection.BindingId);
        var catalog = new AutomationDefinitionStore(database).Read();
        var binding = selection.Draft is { } draft ? DraftBindingOwner.Resolve(catalog, selection.BindingId, draft) :
            catalog.Bindings.SingleOrDefault(item => item.Id == selection.BindingId)
                ?? throw new ConfigurationException("configuration_binding_missing");
        var script = catalog.Scripts.Single(item => item.Id == binding.ScriptId);
        if (selection.ExpectedBindingRevision != (selection.Draft is null ? binding.Revision : 0) ||
            script.Revision != selection.ExpectedScriptRevision)
            throw new ConfigurationException("configuration_binding_revision_conflict");
        var prior = selection.DraftCandidateId is { } id ? controller.Drafts.ReadNative(id, subject, binding.Id,
            selection.Draft ?? throw new ConfigurationException("configuration_draft_missing")) : null;
        var root = catalog.Roots.Single(item => item.Id == script.RootId);
        if (script.Kind == AutomationKind.Generic)
            return new(await controller.BeginBindingAsync(subject, selection, catalog, binding, script, digest, prior), [], null, false);
        if (prior is not null)
        {
            var source = prior.Changes.Single(change => change.Address.ResourceId == BindingConfigurationSource.ResourceId);
            binding = BindingConfigurationSource.Apply(new(instance, contracts), binding, script, source.Tree);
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
        var owner = new BindingEditorSession(selection.SessionId, binding, script, root, editor, revision, rows, candidate,
            binding.Source, binding.Source is not null || candidate is null ? saved : saved.Where(item => candidate.Resources.Any(resource =>
                resource.Path.Equals(item.Key, StringComparison.OrdinalIgnoreCase))).ToDictionary(StringComparer.OrdinalIgnoreCase),
            scopes, sources, baseline, instance, contracts, controller);
        var command = NativeConfigEditorSession.EditorCommand(root, editor.Executable, editor.Arguments.ToImmutableArray(),
            editor.ExclusiveProgram, exclusiveInUserSession);
        current(); cancellation.ThrowIfCancellationRequested();
        var status = await controller.BeginBindingAsync(selection.SessionId, subject,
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
            var snapshot = unpublished ? null : _revisions.Read(address);
            if (change is not null)
                snapshot = new(address, change.ExpectedRevision, binding.UserId, binding.ScriptId, change.Contract, change.Tree);
            if ((snapshot?.Revision ?? 0) != baseline.GetValueOrDefault(resource.ResourceId))
                throw new ConfigurationException("configuration_revision_conflict");
            if (snapshot is null) continue;
            ConfigurationRevisionPolicy.RequireCurrentContract(snapshot, AdapterConfigurationPolicy.Contract(resolved, resource));
            if (change is null) _revisions.FreezeProfileContent(snapshot, default);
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
        var executable = NativeConfigEditorSession.ResolveEditorPath(root, editor.Executable);
        var paths = editor.Scopes.Select(path =>
        {
            var target = NativeConfigEditorSession.ResolveEditorPath(root, path);
            while (!Directory.Exists(Path.GetDirectoryName(target)!)) target = Path.GetDirectoryName(target)!;
            if (target.Equals(root.Path, StringComparison.OrdinalIgnoreCase) ||
                BindingEditorTrees.Within(target.Replace('\\', '/'), executable.Replace('\\', '/')))
                throw new ConfigurationException("configuration_edit_target_invalid");
            return ConfigurationTargetPaths.Canonical(target);
        }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var scopes = paths.Where(path => !paths.Any(other => other != path &&
            BindingEditorTrees.Within(other.Replace('\\', '/'), path.Replace('\\', '/')))).ToArray();
        return scopes.Select(path =>
        {
            var relative = Path.GetRelativePath(root.Path, path).Replace('\\', '/');
            var id = "$editor:" + Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(relative)));
            return new ConfigurationTarget(new(binding.Id, id), 0, BindingConfigurationSource.Contract(script), path)
            { WritePolicy = new([""], [FileObjectKind.Missing, FileObjectKind.File, FileObjectKind.Directory]) };
        }).ToImmutableArray();
    }
}
