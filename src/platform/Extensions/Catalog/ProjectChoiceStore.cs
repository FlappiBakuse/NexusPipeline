using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

internal sealed record CompiledProjectChoice(ConfigurationReadStamp Source, BlobReference Snapshot, BlobReference Content);
internal sealed record ProjectProgramVersion(string Name, string Path, string ArchiveSha256);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record SavedProjectChoice(
    [property: JsonRequired] JsonElement Selection, [property: JsonRequired] ProjectProgramVersion[] ProgramInputs);

internal sealed class ProjectChoiceStore(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
{
    internal const string ResourceId = "$project-choice";
    internal const int MaximumBytes = 81920;
    internal static ConfigurationAddress Address(Guid bindingId) => new(bindingId, ResourceId);

    internal static ProjectProgramVersion[] ProgramInputs(IEnumerable<CompiledResourceTree> resources) =>
        resources.Where(tree => tree.IncludedPaths is not null).OrderBy(tree => tree.Name, StringComparer.Ordinal)
            .Select(tree => new ProjectProgramVersion(tree.Name, tree.Path, tree.Archive!.Sha256)).ToArray();

    internal static byte[] Encode(JsonElement selection, ProjectProgramVersion[] programInputs) =>
        BoundedJson.Serialize(new SavedProjectChoice(selection, programInputs), null, MaximumBytes);

    internal static SavedProjectChoice Decode(byte[] bytes)
    {
        using var parsed = StrictJson.Parse(bytes);
        var choice = parsed.Deserialize<SavedProjectChoice>();
        if (choice?.Selection.ValueKind != JsonValueKind.Object || choice.ProgramInputs is not { Length: <= 8 } ||
            choice.ProgramInputs.Any(value => value is null || !FileTreePolicy.Digest(value.ArchiveSha256)))
            throw new IOException("project_selection_invalid");
        return choice;
    }

    [SupportedOSPlatform("windows")]
    internal ConfigurationSaveResult? Replay(Guid operationId, string subject, Guid bindingId, long bindingRevision,
        long expectedRevision, string extensionId, JsonElement choice, IReadOnlyList<ProjectInputIntent>? intents, string? providerId)
    {
        var digest = RequestDigest(bindingId, bindingRevision, expectedRevision, extensionId, choice, intents);
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        var source = SecretDocumentRows.Find(connection, null, operationId);
        if (source is null) return new ProfileSnapshotService.Revisions(instance, database, contracts)
            .LookupSource(operationId, subject, Address(bindingId), digest);
        if (source.SubjectId != subject || providerId is not null && source.ExtensionId != providerId ||
            source.ProjectChoice?.Change is not { } change ||
            change.Address != Address(bindingId) || change.SourceRequestDigest != digest) throw new Core.Operations.OperationConflictException();
        _ = SecretDocumentRows.ReadCommit(connection, null, source);
        return new ProfileSnapshotService.Revisions(instance, database, contracts).LookupSource(ProjectChoicePublication.Child(operationId),
            subject, Address(bindingId), digest) is { } saved ? saved with { OperationId = operationId } : throw new IOException("project_secret_result_missing");
    }

    internal ConfigurationSaveResult Save(Guid operationId, string subject, long expectedRevision,
        CompiledProjectDocument project, Action requireCurrent, DateTimeOffset acceptedAt)
    {
        requireCurrent();
        var bytes = Encode(project.Selection, ProgramInputs(project.ResourceTrees));
        var content = new RuntimePayloadStore(instance, contracts).PersistContent(bytes, default);
        var tree = new FileTreeSnapshot(FileObjectKind.File, [new("", FileObjectKind.File, content.SizeBytes, content.Sha256)]);
        var change = new ConfigurationRevisionChange(Address(project.BindingId), expectedRevision, project.BindingRevision,
            Contract(project), tree, ConfigurationUpdateKind.Manual)
        { SourceRequestDigest = RequestDigest(project.BindingId, project.BindingRevision, expectedRevision, project.Consumer.Installed.ExtensionId, project.Selection, null) };
        var store = new ProfileSnapshotService.Revisions(instance, database, contracts);
        using var prepared = store.Prepare(change);
        requireCurrent();
        return store.Commit(ProfileSnapshotService.Revisions.Identity(operationId, subject, change), prepared, acceptedAt);
    }

    [SupportedOSPlatform("windows")]
    internal async ValueTask VerifyReplayAsync(SecretDocumentService service, Guid operationId, IReadOnlyList<ProjectProtectedEdit> edits,
        Action requireCurrent, CancellationToken cancellation)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        var source = SecretDocumentRows.Find(connection, null, operationId);
        if (source is null) throw new Core.Operations.OperationConflictException();
        var changes = source.Secrets.Select(change => new SecretDocumentEdit(change.SubjectId, change.Field,
            change.Before.Revision, change.Disposition, edits.SingleOrDefault(edit => edit.Intent.Key == change.Field)?.Value)).ToArray();
        await service.WriteAsync(operationId, source.SubjectId, source.ExtensionId, source.Name,
            source.ExpectedRevision, ReadContent(source.Content), changes,
            requireCurrent, cancellation, projectChoice: source.ProjectChoice, execution: null).ConfigureAwait(false);
    }

    private byte[] ReadContent(BlobReference content)
    {
        using var stream = new RuntimePayloadStore(instance, contracts).OpenVerified(content);
        var bytes = new byte[content.SizeBytes];
        stream.ReadExactly(bytes);
        return bytes;
    }

    [SupportedOSPlatform("windows")]
    internal async ValueTask<ConfigurationSaveResult> SaveProtectedAsync(SecretDocumentService service, Guid operationId, string subject,
        long expectedRevision, CompiledProjectDocument project, IReadOnlyList<ProjectProtectedEdit> edits, Action requireCurrent,
        DateTimeOffset acceptedAt, CancellationToken cancellation)
    {
        var extension = project.Provider.Installed.ExtensionId;
        var required = project.ProtectedInputs.Select(input => input.Key).ToHashSet(StringComparer.Ordinal);
        if (edits.Any(edit => !required.Contains(edit.Intent.Key))) throw new IOException("project_protected_input_unmapped");
        var changes = new List<SecretDocumentEdit>();
        var fields = new SecretFieldStore(instance, database, null);
        foreach (var key in required.Order(StringComparer.Ordinal))
        {
            var edit = edits.SingleOrDefault(edit => edit.Intent.Key == key);
            var state = await fields.GetStateAsync(new(extension, project.BindingId, key), cancellation).ConfigureAwait(false);
            changes.Add(new(project.BindingId, key, edit?.Intent.ExpectedRevision ?? state.Revision,
                edit?.Intent.Disposition ?? Core.Secrets.SecretDisposition.Keep, edit?.Value));
        }
        var bytes = Encode(project.Selection, ProgramInputs(project.ResourceTrees));
        var content = new RuntimePayloadStore(instance, contracts).PersistContent(bytes, cancellation);
        var tree = new FileTreeSnapshot(FileObjectKind.File, [new("", FileObjectKind.File, content.SizeBytes, content.Sha256)]);
        var change = new ConfigurationRevisionChange(Address(project.BindingId), expectedRevision, project.BindingRevision,
            Contract(project), tree, ConfigurationUpdateKind.Manual)
        { SourceRequestDigest = RequestDigest(project.BindingId, project.BindingRevision, expectedRevision, project.Consumer.Installed.ExtensionId,
            project.Selection, edits.Select(edit => edit.Intent).ToArray()) };
        using var prepared = new ProfileSnapshotService.Revisions(instance, database, contracts).Prepare(change);
        var publication = prepared.Use((frozen, manifest) => new ProjectChoicePublication(frozen, manifest, acceptedAt));
        long revision;
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
            revision = ExtensionDocumentRows.Read(connection, null, extension, ProjectChoicePublication.Name(project.BindingId))?.Revision ?? 0;
        await service.WriteAsync(operationId, subject, extension, ProjectChoicePublication.Name(project.BindingId), revision, bytes,
            changes, requireCurrent, cancellation, projectChoice: publication, execution: null).ConfigureAwait(false);
        return Replay(operationId, subject, project.BindingId, project.BindingRevision, expectedRevision,
            project.Consumer.Installed.ExtensionId, project.Selection, edits.Select(edit => edit.Intent).ToArray(), null)!;
    }

    internal static ConfigurationContractStamp Contract(CompiledProjectDocument project) => Contract(project.ScriptRevision,
        project.RootId, project.RootRevision, project.Consumer.Installed.Package.ManifestSha256,
        project.Provider.Installed.Package.ManifestSha256, project.CompilerId);

    internal static ConfigurationContractStamp Contract(long scriptRevision, Guid rootId, long rootRevision,
        string consumer, string provider, string compilerId) => new(1,
        Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(new
        {
            format = "nexus.project-choice-contract", version = 1, ScriptRevision = scriptRevision, RootId = rootId, RootRevision = rootRevision,
            consumer, provider, CompilerId = compilerId
        }, null))), null, false);

    private static string RequestDigest(Guid bindingId, long bindingRevision, long expectedRevision, string extensionId, JsonElement choice,
        IReadOnlyList<ProjectInputIntent>? intents)
    {
        var ordinary = new { format = "nexus.project-choice-request", version = 1, bindingId, bindingRevision, expectedRevision, extensionId, choice };
        return Convert.ToHexStringLower(SHA256.HashData(intents is not { Count: > 0 } ? BoundedJson.Serialize(ordinary, null) :
            BoundedJson.Serialize(new { ordinary, protectedInputs = intents.OrderBy(item => item.Key, StringComparer.Ordinal) }, null)));
    }
}

[SupportedOSPlatform("windows")]
internal sealed class ProjectChoiceLease : IDisposable
{
    private readonly RuntimeInstance _instance;
    private readonly InstanceLease _lease;
    private readonly StoredConfigurationRevision _saved;
    private readonly ResourceOperationLease _root;
    private readonly List<IDisposable> _held = [];
    private readonly long _bindingRevision;
    private readonly string _extensionId;
    private readonly ProjectProgramVersion[] _programInputs;
    private bool _disposed;
    internal JsonElement Selection { get; }
    internal CompiledProjectChoice Proof { get; }

    internal ProjectChoiceLease(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ResourceLeaseManager resources, ContractReader contracts, Guid bindingId, long bindingRevision, string extensionId)
    {
        _instance = instance; _lease = lease;
        _bindingRevision = bindingRevision; _extensionId = extensionId;
        lease.VerifyHeld(instance); var address = ProjectChoiceStore.Address(bindingId);
        _root = resources.TryAcquire(Guid.NewGuid(), [new(ProfileSnapshotService.Revisions.ResourceKey(address), ResourceClaimMode.Reference),
            new("automation:definitions", ResourceClaimMode.Reference), new("runtime:payloads", ResourceClaimMode.Reference)]).Lease
            ?? throw new IOException("project_selection_unavailable");
        try
        {
            _saved = new ProfileSnapshotService.Revisions(instance, database, contracts).ReadStored(address) ?? throw new IOException("project_selection_required");
            var entry = _saved.Revision.Tree.Entries.SingleOrDefault(item => item.RelativePath == "" && item.Kind == FileObjectKind.File);
            if (_saved.Revision.Tree.Shape != FileObjectKind.File || entry is null || entry.SizeBytes is < 1 or > ProjectChoiceStore.MaximumBytes)
                throw new IOException("project_selection_invalid");
            var blobs = new RuntimePayloadStore(instance, contracts);
            var content = new BlobReference($"blobs/content/{entry.Sha256}.bin", entry.SizeBytes, entry.Sha256!);
            _held.Add(blobs.OpenVerified(_saved.Manifest));
            var input = blobs.OpenVerified(content); _held.Add(input);
            var bytes = new byte[checked((int)input.Length)]; input.ReadExactly(bytes);
            var choice = ProjectChoiceStore.Decode(bytes);
            Selection = choice.Selection;
            _programInputs = choice.ProgramInputs;
            Proof = new(new(address, _saved.Revision.Revision, bindingRevision, _saved.Revision.Contract, "", content.Sha256), _saved.Manifest, content);
            var catalog = new AutomationDefinitionStore(database).Read();
            var binding = catalog.Bindings.SingleOrDefault(item => item.Id == bindingId);
            var script = catalog.Scripts.SingleOrDefault(item => item.Id == binding?.ScriptId);
            if (binding?.Revision != bindingRevision || script?.ExtensionId != extensionId ||
                script.AdapterResources.Any(item => item.ResourceId == ProjectChoiceStore.ResourceId))
                throw new IOException("project_selection_owner_changed");
        }
        catch { Dispose(); throw; }
    }

    internal void RequireProject(CompiledProjectDocument project)
    {
        RequireLive();
        if (project.BindingId != Proof.Source.Address.BindingId || project.BindingRevision != _bindingRevision ||
            project.Consumer.Installed.ExtensionId != _extensionId || ProjectChoiceStore.Contract(project) != _saved.Revision.Contract ||
            !JsonElement.DeepEquals(project.Selection, Selection) ||
            !_programInputs.SequenceEqual(ProjectChoiceStore.ProgramInputs(project.ResourceTrees)))
            throw new IOException("project_selection_contract_changed");
    }

    internal void RequireLive()
    {
        ObjectDisposedException.ThrowIf(_disposed, this); _lease.VerifyHeld(_instance);
        if (!_root.IsActive) throw new IOException("project_selection_unavailable");
    }

    internal void RequirePreview(SelectedProjectSource source, ProjectCompilerInstallation consumer,
        ProjectCompilerInstallation provider, string compilerId, JsonElement selection)
    {
        RequireLive();
        if (source.Binding.Id != Proof.Source.Address.BindingId || source.Binding.Revision != _bindingRevision ||
            consumer.Metadata.ExtensionId != _extensionId || !JsonElement.DeepEquals(selection, Selection) ||
            ProjectChoiceStore.Contract(source.Script.Revision, source.Root.Id, source.Root.Revision,
                consumer.Metadata.Package.ManifestSha256, provider.Metadata.Package.ManifestSha256, compilerId) != _saved.Revision.Contract)
            throw new IOException("project_selection_contract_changed");
    }

    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        for (var index = _held.Count - 1; index >= 0; index--) _held[index].Dispose();
        _root.Dispose();
    }
}

internal sealed record ProjectChoicePublication(ConfigurationRevisionChange Change, BlobReference Manifest, DateTimeOffset AcceptedAt)
{
    internal static Guid Child(Guid operation) => new(SHA256.HashData(operation.ToByteArray()).AsSpan(0, 16));
    internal static string Name(Guid binding) => "project-choice-" + binding.ToString("N");
}

[SupportedOSPlatform("windows")]
internal static class ProjectChoicePublisher
{
    internal static void RequireCompleted(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        SqliteConnection connection, SqliteTransaction transaction, Guid operation, string subject, ProjectChoicePublication publication)
    {
        var child = ProjectChoicePublication.Child(operation); var change = publication.Change;
        if (OperationRows.ReadExisting(connection, transaction, ProfileSnapshotService.Revisions.Identity(child, subject, change))?.Status != "completed")
            throw new IOException("project_secret_result_unbound");
        var (item, source) = ConfigurationBatchReceipt.ReadSingle(connection, transaction, child);
        if (item.Address != change.Address || item.Revision != change.ExpectedRevision + 1 || !item.Changed || source != change.SourceRequestDigest)
            throw new IOException("project_secret_result_unbound");
        var saved = ConfigurationRevisionRows.Read(connection, transaction, change.Address, change.ExpectedRevision + 1,
            new RuntimePayloadStore(instance, contracts), null);
        if (saved.Manifest != publication.Manifest) throw new IOException("project_secret_manifest_changed");
    }
    internal static void Validate(ProjectChoicePublication value, Guid operation, string name, BlobReference content)
    {
        var change = ConfigurationRevisionPolicy.Freeze(value.Change);
        if (name != ProjectChoicePublication.Name(change.Address.BindingId) || change.Address.ResourceId != ProjectChoiceStore.ResourceId ||
            change.Kind != ConfigurationUpdateKind.Manual || change.SourceRequestDigest is null ||
            change.Tree.Shape != FileObjectKind.File || change.Tree.Entries.Count != 1 || change.Tree.Entries[0] is not { RelativePath: "", Kind: FileObjectKind.File } entry ||
            entry.SizeBytes != content.SizeBytes || entry.Sha256 != content.Sha256 || ProjectChoicePublication.Child(operation) == operation ||
            value.Manifest.RelativePath != $"blobs/plans/{value.Manifest.Sha256}.json")
            throw new IOException("project_secret_publication_invalid");
    }

    internal static ConfigurationSaveResult Commit(RuntimeInstance instance, NexusPipeline.Platform.Storage.Sqlite.NexusStateDatabase database, ContractReader contracts,
        SqliteConnection connection, SqliteTransaction transaction, Guid operation, string subject, ProjectChoicePublication publication)
    {
        var store = new ProfileSnapshotService.Revisions(instance, database, contracts);
        using var prepared = store.Prepare(publication.Change);
        return prepared.Use((change, manifest) =>
        {
            if (manifest != publication.Manifest) throw new IOException("project_secret_manifest_changed");
            var child = ProjectChoicePublication.Child(operation);
            return store.CommitInside(connection, transaction, ProfileSnapshotService.Revisions.Identity(child, subject, change), change, manifest,
                publication.AcceptedAt) with { OperationId = operation };
        });
    }
}
