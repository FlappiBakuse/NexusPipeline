using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Extensibility.Compilation;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
internal sealed class ProjectCompilationService
{
    internal bool IsSimulation => _lease.IsSimulation;
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly InstanceLease _lease;
    private readonly ResourceLeaseManager _resources;
    private readonly ContractReader _contracts;
    private readonly PayloadApplyRoots _roots;
    private readonly ExtensionActivator _activator;
    private readonly SecretDocumentService? _secretDocuments;
    private readonly ProjectSaveFlights _saves;

    internal ProjectCompilationService(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ResourceLeaseManager resources, ContractReader contracts, PayloadApplyRoots roots, ExtensionActivator activator,
        SecretDocumentService? secretDocuments)
    {
        lease.VerifyHeld(instance); lease.RequireExtensionActivator(activator, resources);
        _instance = instance; _database = database; _lease = lease; _resources = resources;
        _contracts = contracts; _roots = roots; _activator = activator;
        _secretDocuments = secretDocuments;
        _saves = ProjectSaveFlights.For(lease);
    }

    internal static void RequireNonPreviewSelection(JsonElement selection)
    {
        if (selection.ValueKind != JsonValueKind.Object || selection.TryGetProperty("SourcePreview", out _))
            throw new IOException("project_selection_invalid");
    }

    internal async ValueTask<JsonElement> DiscoverAsync(Guid bindingId, long bindingRevision, string extensionId,
        JsonElement selection, Action requireCaller, CancellationToken cancellation, ProjectBindingDraft? draft)
    {
        requireCaller(); cancellation.ThrowIfCancellationRequested();
        RequireNonPreviewSelection(selection);
        using var parsed = StrictJson.Parse(BoundedJson.Serialize(selection, null, 65536));
        var choice = parsed.RootElement.Clone();
        using var root = Hold(extensionId); var consumer = Installation(extensionId);
        var use = RequireConsumer(consumer);
        using var providerRoot = Hold(use.ExtensionId); var provider = Installation(use.ExtensionId);
        RequireProvider(provider, use.CompilerId);
        void Live()
        {
            cancellation.ThrowIfCancellationRequested(); requireCaller(); _lease.VerifyHeld(_instance);
            if (!root.IsActive || !providerRoot.IsActive) throw new IOException("project_compiler_lease_ended");
            consumer.RequireActive(); provider.RequireActive();
        }
        using var selected = new SelectedProjectSource(_instance, _database, _lease, _resources, bindingId, bindingRevision, extensionId, Live, draft: draft?.Owner, actualRoot: null);
        using var mounts = draft?.Batch is null ? null : new ProjectConfigMounts(_instance, _database, _lease, _resources, selected,
            staged: draft.Batch, cancellation: cancellation, actualRoot: null);
        return await _activator.Compilers.UseAsync(use.ExtensionId, use.CompilerId, async (compiler, current) =>
        {
            void Check() { Live(); current(); }
            using var source = new SelectedSourcePort(selected, Check, cancellation, mounts);
            var result = await compiler.DiscoverAsync(source, choice, cancellation).ConfigureAwait(false);
            using var output = StrictJson.Parse(BoundedJson.Serialize(result, null, 262144));
            selected.RequireCurrent(); consumer.RequireCurrent(); provider.RequireCurrent(); Check();
            return output.RootElement.Clone();
        }, cancellation).ConfigureAwait(false);
    }

    internal ProjectEditorContext ReadContext(Guid bindingId, Action requireCaller, string? requiredProvider, bool readSelection,
        ProjectBindingDraft? draft)
    {
        requireCaller(); _lease.VerifyHeld(_instance);
        var definitions = new AutomationDefinitionStore(_database).Read();
        var binding = draft is null ? definitions.Bindings.SingleOrDefault(item => item.Id == bindingId) ?? throw new IOException("project_binding_missing") :
            DraftBindingOwner.Resolve(definitions, bindingId, draft.Owner);
        var script = definitions.Scripts.SingleOrDefault(item => item.Id == binding.ScriptId) ?? throw new IOException("project_script_missing");
        var extension = script.ExtensionId ?? throw new IOException("project_compiler_declaration_required");
        using var root = Hold(extension); var consumer = Installation(extension); var use = RequireConsumer(consumer);
        if (requiredProvider is not null && use.ExtensionId != requiredProvider) throw new UnauthorizedAccessException("project_frontend_provider_unbound");
        using var providerRoot = Hold(use.ExtensionId); var provider = Installation(use.ExtensionId); RequireProvider(provider, use.CompilerId);
        using var selected = new SelectedProjectSource(_instance, _database, _lease, _resources, binding.Id, binding.Revision, extension, requireCaller, draft: draft?.Owner, actualRoot: null);
        if (draft is not null)
        {
            var change = draft.Batch?.Changes.SingleOrDefault(item => item.Address == ProjectChoiceStore.Address(binding.Id));
            JsonElement? staged = null;
            if (change is not null)
            {
                if (change.Contract != ProjectChoiceStore.Contract(script.Revision, selected.Root.Id, selected.Root.Revision,
                    consumer.Metadata.Package.ManifestSha256, provider.Metadata.Package.ManifestSha256, use.CompilerId))
                    throw new IOException("project_selection_contract_changed");
                if (readSelection)
                {
                    var entry = change.Tree.Entries.Single();
                    var blobs = new RuntimePayloadStore(_instance, _contracts);
                    using var input = blobs.OpenVerified(new($"blobs/content/{entry.Sha256}.bin", entry.SizeBytes, entry.Sha256!));
                    var bytes = new byte[checked((int)input.Length)]; input.ReadExactly(bytes);
                    staged = ProjectChoiceStore.Decode(bytes).Selection;
                }
            }
            selected.RequireCurrent(); consumer.RequireCurrent(); provider.RequireCurrent(); requireCaller();
            return new(binding.Id, binding.Revision, extension, use.ExtensionId, use.CompilerId, script.Name, change is null ? 0 : 1, staged,
                selected.Script.AdapterResources.IsEmpty)
                { IsDraft = true, ProtectedInputs = readSelection ? draft.Secrets?.States ?? [] : [] };
        }
        var saved = new ProfileSnapshotService.Revisions(_instance, _database, _contracts).ReadStored(ProjectChoiceStore.Address(binding.Id));
        JsonElement? selection = null; long revision = 0;
        if (saved is not null)
        {
            revision = saved.Revision.Revision;
            if (readSelection)
            {
                using var choice = new ProjectChoiceLease(_instance, _database, _lease, _resources, _contracts, binding.Id, binding.Revision, extension);
                selection = choice.Selection; revision = choice.Proof.Source.ExpectedRevision; choice.RequireLive();
            }
        }
        selected.RequireCurrent(); consumer.RequireCurrent(); provider.RequireCurrent(); requireCaller();
        return new(binding.Id, binding.Revision, extension, use.ExtensionId, use.CompilerId, script.Name, revision, selection,
            selected.Script.AdapterResources.IsEmpty)
            { ProtectedInputs = readSelection ? ProjectInputStates.Read(_instance, _database, _contracts, use.ExtensionId, binding.Id) : [] };
    }

    internal async ValueTask<ProjectSaveOutcome> FinishAsync(Guid operationId, string subject, Guid bindingId, long bindingRevision,
        long expectedRevision, string extensionId, string providerId, JsonElement selection, IReadOnlyList<ProjectInputIntent> intents,
        Action requireCaller, CancellationToken cancellation)
    {
        requireCaller(); _lease.VerifyHeld(_instance);
        RequireNonPreviewSelection(selection);
        ExtensionIdentifiers.Require(providerId);
        var digest = ProjectSaveClosure.Digest(bindingId, bindingRevision, expectedRevision, extensionId, providerId, selection, intents);
        using var closing = _saves.Close(operationId, subject, digest);
        await closing.DrainAsync(cancellation).ConfigureAwait(false);
        requireCaller(); cancellation.ThrowIfCancellationRequested(); _lease.VerifyHeld(_instance);
        if (ProjectSaveClosure.IsClosed(_database, operationId, subject, digest)) return new("notAccepted", null);
        try
        {
            var saved = new ProjectChoiceStore(_instance, _database, _contracts).Replay(operationId, subject, bindingId,
                bindingRevision, expectedRevision, extensionId, selection, intents, providerId);
            if (saved is not null) return new("committed", saved);
        }
        catch (IOException error) when (error.Message == "project_secret_publication_pending") { return new("pending", null); }
        ProjectSaveClosure.CloseAbsent(_database, operationId, subject, digest, requireCaller);
        return new("notAccepted", null);
    }

    internal ProjectSaveOutcome ReadOutcome(Guid operationId, string subject, Guid bindingId, long bindingRevision, long expectedRevision,
        string extensionId, string providerId, JsonElement selection, IReadOnlyList<ProjectInputIntent> intents, Action requireCaller)
    {
        requireCaller(); _lease.VerifyHeld(_instance);
        RequireNonPreviewSelection(selection);
        var digest = ProjectSaveClosure.Digest(bindingId, bindingRevision, expectedRevision, extensionId, providerId, selection, intents);
        if (ProjectSaveClosure.IsClosed(_database, operationId, subject, digest)) return new("notAccepted", null);
        try
        {
            var saved = new ProjectChoiceStore(_instance, _database, _contracts).Replay(operationId, subject, bindingId, bindingRevision,
                expectedRevision, extensionId, selection, intents, providerId);
            requireCaller(); return new(saved is null ? "pending" : "committed", saved);
        }
        catch (IOException error) when (error.Message == "project_secret_publication_pending") { return new("pending", null); }
    }

    internal ValueTask<T> UseAsync<T>(Guid bindingId, long expectedBindingRevision, string extensionId, JsonElement selection,
        Action requireCaller, Func<CompiledProjectSnapshot, Action, Action, ValueTask<T>> publish, CancellationToken cancellation,
        ProjectChoiceLease? choice, ResourceOperationLease? actualRoot)
    {
        RequireNonPreviewSelection(selection);
        return CompileAsync(bindingId, expectedBindingRevision, extensionId, selection, requireCaller,
            (selected, configurations, consumer, provider, compilerId, chosen, graph, current, live) =>
            {
                var snapshot = Capture(selected, configurations, consumer, provider, compilerId, chosen, graph, cancellation, choice);
                current(); return publish(snapshot, current, live);
            },
            cancellation, choice, actualRoot, null);
    }

    internal async ValueTask<T> PreviewAsync<T>(Guid bindingId, long bindingRevision, string extensionId, JsonElement? selection,
        Action requireCaller, Func<ProjectPreviewSource, Action, ValueTask<T>> publish, CancellationToken cancellation, ProjectBindingDraft? draft)
    {
        if (draft is not null && selection is null) selection = ReadContext(bindingId, requireCaller, draft: draft, requiredProvider: null, readSelection: true).Selection ?? throw new IOException("project_selection_unavailable");
        using var choice = selection is null ? new ProjectChoiceLease(_instance, _database, _lease, _resources, _contracts,
            bindingId, bindingRevision, extensionId) : null;
        return await CompileAsync(bindingId, bindingRevision, extensionId, selection ?? choice!.Selection, requireCaller,
            (selected, configurations, consumer, provider, compilerId, chosen, graph, current, _) =>
            {
                choice?.RequirePreview(selected, consumer, provider, compilerId, chosen);
                var readSet = choice is null ? configurations.ReadSet : ConfigurationReadPolicy.Freeze(
                    configurations.ReadSet.Append(choice.Proof.Source).ToArray());
                RequireSecretPermission(graph.ProtectedInputs, provider);
                var executable = graph.CanExecute && (draft is null ? BindProtected(graph.ProtectedInputs, provider, bindingId, cancellation)
                    .All(input => input.Reference.SecretId is not null) : graph.ProtectedInputs.All(input =>
                        draft.Secrets?.States.Any(state => state.Key == input.Key && state.IsReadable) == true));
                return publish(ProjectPreviewSource.Create(selected, graph, consumer, provider, chosen, readSet, executable), current);
            }, cancellation, choice, draft: draft, actualRoot: null).ConfigureAwait(false);
    }

    private async ValueTask<T> CompileAsync<T>(Guid bindingId, long expectedBindingRevision, string extensionId, JsonElement selection,
        Action requireCaller, Func<SelectedProjectSource, ProjectConfigMounts, ProjectCompilerInstallation, ProjectCompilerInstallation,
            string, JsonElement, FrozenCompilation, Action, Action, ValueTask<T>> publish, CancellationToken cancellation,
        ProjectChoiceLease? choice, ResourceOperationLease? actualRoot, ProjectBindingDraft? draft)
    {
        ArgumentNullException.ThrowIfNull(requireCaller); ArgumentNullException.ThrowIfNull(publish);
        cancellation.ThrowIfCancellationRequested(); requireCaller(); _lease.VerifyHeld(_instance);
        if (selection.ValueKind != JsonValueKind.Object) throw new IOException("project_selection_invalid");
        using var parsed = StrictJson.Parse(BoundedJson.Serialize(selection, null, 65536)); var chosen = parsed.RootElement.Clone();
        using var root = Hold(extensionId);
        var consumer = Installation(extensionId);
        var use = RequireConsumer(consumer);
        using var providerRoot = Hold(use.ExtensionId);
        var provider = Installation(use.ExtensionId);
        RequireProvider(provider, use.CompilerId);
        // The caller guard re-reads capabilities and the client session from storage, and the compiler calls it
        // once per source operation, so it is validated per bounded interval instead of per call.
        long callerValidatedAt = 0;
        void Check()
        {
            cancellation.ThrowIfCancellationRequested();
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (callerValidatedAt == 0 || now - callerValidatedAt >= System.Diagnostics.Stopwatch.Frequency / 4)
            {
                requireCaller(); callerValidatedAt = now;
            }
            _lease.VerifyHeld(_instance);
            if (!root.IsActive || !providerRoot.IsActive) throw new IOException("project_compiler_lease_ended");
            consumer.RequireActive(); provider.RequireActive(); choice?.RequireLive();
        }
        using var selected = new SelectedProjectSource(_instance, _database, _lease, _resources,
            bindingId, expectedBindingRevision, extensionId, Check, actualRoot, draft?.Owner);
        if (selected.Script.AdapterResources.Any(item => item.ResourceId == ProjectChoiceStore.ResourceId))
            throw new IOException("project_selection_resource_collision");
        using var configurations = new ProjectConfigMounts(_instance, _database, _lease, _resources, selected, actualRoot, draft?.Batch, cancellation);
        return await _activator.Compilers.UseAsync(use.ExtensionId, use.CompilerId, async (compiler, requireProvider) =>
        {
            var active = true;
            void Live()
            {
                if (!active) throw new ObjectDisposedException(nameof(ProjectCompilationService));
                Check(); requireProvider(); configurations.RequireLive();
            }
            void Current()
            {
                // Publication must observe revocation even inside the source-read validation interval.
                Live(); requireCaller(); consumer.RequireCurrent(); provider.RequireCurrent(); configurations.RequireCurrent(); choice?.RequireLive();
            }
            try
            {
                using var source = new SelectedSourcePort(selected, Live, cancellation, configurations);
                var graph = CompilationGraph.Freeze(await compiler.CompileAsync(source, chosen, cancellation).ConfigureAwait(false));
                Current();
                return await publish(selected, configurations, consumer, provider, use.CompilerId, chosen, graph, Current, Live).ConfigureAwait(false);
            }
            finally { active = false; }
        }, cancellation).ConfigureAwait(false);
    }

    internal async ValueTask<ConfigurationSaveResult> SaveAsync(Guid operationId, string subject, Guid bindingId, long bindingRevision,
        long expectedRevision, string extensionId, JsonElement selection, Action requireCaller, DateTimeOffset acceptedAt, CancellationToken cancellation,
        IReadOnlyList<ProjectProtectedEdit>? protectedInputs, string? providerId)
    {
        requireCaller(); cancellation.ThrowIfCancellationRequested(); _lease.VerifyHeld(_instance);
        RequireNonPreviewSelection(selection);
        if (operationId == Guid.Empty || string.IsNullOrWhiteSpace(subject) || subject.Length > 256 || subject.Any(char.IsControl) ||
            expectedRevision is < 0 or >= 9007199254740991) throw new ArgumentException("project_selection_request_invalid");
        var provider = ProviderId(extensionId);
        if (providerId is not null && providerId != provider) throw new IOException("project_provider_changed");
        var digest = ProjectSaveClosure.Digest(bindingId, bindingRevision, expectedRevision, extensionId, provider, selection,
            protectedInputs?.Select(value => value.Intent).ToArray());
        using var callback = _saves.Begin(operationId, subject, digest);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation, callback.Cancellation);
        cancellation = lifetime.Token;
        if (ProjectSaveClosure.IsClosed(_database, operationId, subject, digest)) throw new IOException("project_operation_closed");
        var store = new ProjectChoiceStore(_instance, _database, _contracts);
        if (store.Replay(operationId, subject, bindingId, bindingRevision, expectedRevision, extensionId, selection,
            protectedInputs?.Select(value => value.Intent).ToArray(), provider) is { } replay)
        {
            if (protectedInputs is { Count: > 0 }) await store.VerifyReplayAsync(
                _secretDocuments ?? throw new IOException("project_secret_owner_unavailable"), operationId, protectedInputs, requireCaller, cancellation).ConfigureAwait(false);
            return replay;
        }
        using var root = _resources.TryAcquire(operationId, [new(ProfileSnapshotService.Revisions.ResourceKey(ProjectChoiceStore.Address(bindingId)),
            ResourceClaimMode.Mutation), new("runtime:payloads", ResourceClaimMode.Reference)]).Lease
            ?? throw new IOException("project_selection_unavailable");
        return await UseAsync(bindingId, bindingRevision, extensionId, selection, requireCaller, async (snapshot, current, _) =>
        {
            if (!root.IsActive) throw new IOException("project_selection_unavailable");
            if (!snapshot.Value.ProtectedInputs.IsEmpty || protectedInputs is { Count: > 0 })
                return await store.SaveProtectedAsync(_secretDocuments ?? throw new IOException("project_secret_owner_unavailable"),
                    operationId, subject, expectedRevision, snapshot.Value, protectedInputs ?? [], current, acceptedAt, cancellation).ConfigureAwait(false);
            return store.Save(operationId, subject, expectedRevision, snapshot.Value, current, acceptedAt);
        }, cancellation, null, null).ConfigureAwait(false);
    }

    internal async ValueTask<string> DraftOperationAsync(BindingDrafts drafts, ProjectBindingDraft draft, Guid operationId,
        string subject, Guid bindingId, long expectedChoice, string extensionId, string providerId, JsonElement selection,
        ProjectProtectedEdits edits, bool submit, bool finish, Action requireCaller, CancellationToken cancellation)
    {
        requireCaller(); cancellation.ThrowIfCancellationRequested();
        RequireNonPreviewSelection(selection);
        var digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(BoundedJson.Serialize(new
        {
            draft.Owner, draft.CandidateId, request = ProjectSaveClosure.Digest(bindingId, 1, expectedChoice, extensionId, providerId, selection, edits.Intents)
        }, null)));
        if (!submit)
        {
            using var closing = finish ? _saves.Close(operationId, subject, digest) : null;
            if (closing is not null) await closing.DrainAsync(cancellation).ConfigureAwait(false);
            requireCaller();
            if (drafts.IsStaged(operationId, subject, Guid.Empty, digest)) return "staged";
            if (finish) ProjectSaveClosure.CloseAbsent(_database, operationId, subject, digest, requireCaller);
            return finish || ProjectSaveClosure.IsClosed(_database, operationId, subject, digest) ? "notAccepted" : "pending";
        }
        using var callback = _saves.Begin(operationId, subject, digest);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(callback.Cancellation, cancellation);
        if (ProjectSaveClosure.IsClosed(_database, operationId, subject, digest)) throw new IOException("project_operation_closed");
        var proofs = DraftProjectSecrets.Proofs(_instance, _database, operationId, providerId, bindingId, edits.Values);
        if (drafts.IsStaged(operationId, subject, Guid.Empty, digest))
        {
            drafts.ReadProtections(operationId, subject, bindingId, draft.Owner)?.RequireProofs(proofs);
            return "staged";
        }
        var hasChoice = draft.Batch?.Changes.Any(change => change.Address == ProjectChoiceStore.Address(bindingId)) == true;
        if (expectedChoice != (hasChoice ? 1 : 0)) throw new ConfigurationException("configuration_revision_conflict");
        return await CompileAsync(bindingId, 1, extensionId, selection, requireCaller,
            (source, mounts, consumer, provider, compilerId, chosen, graph, current, _) =>
            {
                if (provider.Metadata.ExtensionId != providerId) throw new IOException("project_provider_changed");
                if (graph.PreviewIndex is null) throw new IOException("project_preview_undeclared");
                RequireSecretPermission(graph.ProtectedInputs, provider);
                var secrets = DraftProjectSecrets.Prepare(_instance, providerId, bindingId, graph.ProtectedInputs.Select(item => item.Key).ToArray(),
                    edits.Values, draft.Secrets, proofs);
                var saved = mounts.Mounts.Select(mount => new ConfigurationRevisionChange(mount.Saved.Address, 0, 1,
                    mount.Saved.Contract, mount.Saved.Tree, ConfigurationUpdateKind.Manual)).ToList();
                var programs = graph.ResourceTrees.Where(resource => resource.IncludedPaths is not null)
                    .OrderBy(resource => resource.Name, StringComparer.Ordinal).Select(resource =>
                    {
                        RequireResourceIsolation(resource, mounts);
                        var archive = source.CaptureResource(resource.Path, resource.IncludedPaths, lifetime.Token).Archive;
                        return new ProjectProgramVersion(resource.Name, resource.Path,
                            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(BoundedJson.Serialize(archive, null))));
                    }).ToArray();
                var content = new RuntimePayloadStore(_instance, _contracts).PersistContent(ProjectChoiceStore.Encode(chosen, programs), lifetime.Token);
                var tree = new FileTreeSnapshot(FileObjectKind.File, [new("", FileObjectKind.File, content.SizeBytes, content.Sha256)]);
                var contract = ProjectChoiceStore.Contract(source.Script.Revision, source.Root.Id, source.Root.Revision,
                    consumer.Metadata.Package.ManifestSha256, provider.Metadata.Package.ManifestSha256, compilerId);
                saved.Add(new(ProjectChoiceStore.Address(bindingId), 0, 1, contract, tree, ConfigurationUpdateKind.Manual));
                current(); lifetime.Token.ThrowIfCancellationRequested();
                drafts.StageManaged(operationId, subject, digest, draft.Owner, new(saved.ToImmutableArray()), secrets,
                    new(source.Root.Id, source.Root.Revision, consumer.Metadata, provider.Metadata));
                return ValueTask.FromResult("staged");
            }, lifetime.Token, draft: draft, choice: null, actualRoot: null).ConfigureAwait(false);
    }

    internal async ValueTask<T> UseSavedAsync<T>(Guid bindingId, long bindingRevision, string extensionId, Action requireCaller,
        Func<CompiledProjectSnapshot, Action, Action, ValueTask<T>> publish, CancellationToken cancellation, ResourceOperationLease? actualRoot)
    {
        requireCaller();
        using var choice = new ProjectChoiceLease(_instance, _database, _lease, _resources, _contracts, bindingId, bindingRevision, extensionId);
        return await UseAsync(bindingId, bindingRevision, extensionId, choice.Selection, requireCaller, publish, cancellation, choice, actualRoot).ConfigureAwait(false);
    }

    private CompiledProjectSnapshot Capture(SelectedProjectSource selected, ProjectConfigMounts configurations,
        ProjectCompilerInstallation consumer, ProjectCompilerInstallation provider, string compilerId, JsonElement selection,
        FrozenCompilation graph, CancellationToken cancellation, ProjectChoiceLease? choice)
    {
        var blobs = new RuntimePayloadStore(_instance, _contracts);
        var resources = ImmutableArray.CreateBuilder<CompiledResourceTree>(); var resourceContents = new List<BlobReference>();
        foreach (var resource in graph.ResourceTrees)
        {
            RequireResourceIsolation(resource, configurations);
            if (resource.ReadOnlySource)
            {
                resources.Add(new(resource.Name, resource.Path, null)
                {
                    SourceRoot = selected.Root.Path,
                    SourceIdentity = selected.BindReadOnlyResource(resource.Path, cancellation)
                });
                continue;
            }
            var captured = selected.CaptureResource(resource.Path, resource.IncludedPaths, cancellation);
            resources.Add(new(resource.Name, resource.Path, blobs.PersistPlan(BoundedJson.Serialize(captured.Archive, null)))
                {
                    IncludedPaths = resource.IncludedPaths?.ToImmutableArray(),
                    SourceRoot = resource.IncludedPaths is null ? null : selected.Root.Path
                });
            if (resource.IncludedPaths is null) resourceContents.AddRange(captured.Archive.Contents);
        }
        var contents = graph.Persist(blobs, cancellation).ToDictionary(item => item.Name, item => item.Content, StringComparer.Ordinal);
        var source = selected.Freeze(cancellation);
        var metadata = configurations.Metadata.ToDictionary(item => item.ResourceId, StringComparer.Ordinal);
        var document = new CompiledProjectDocument("nexus.compiled-project", 1, _instance.InstanceId, source.BindingId,
            source.BindingRevision, source.ScriptRevision, source.RootId, source.RootRevision, source.RootIdentity,
            new(consumer.Metadata, consumer.PersistManifest(blobs, cancellation)),
            new(provider.Metadata, provider.PersistManifest(blobs, cancellation)), compilerId, selection,
            source.Directories, source.Files.Select(item => new CompiledSourceFile(item.Path, item.Identity, item.Content)).ToImmutableArray(),
            configurations.Mounts.Select(item => new CompiledConfigMount(metadata[item.Saved.Address.ResourceId], item.Manifest)).ToImmutableArray(),
            configurations.ReadSet, configurations.Capture(), resources.ToImmutable(), graph.RootIndex,
            graph.Assets.Select(item => new CompiledProjectAsset(item.Name, item.Kind, contents[item.Name], item.References)).ToImmutableArray(),
            graph.ExecutionView) { CanExecute = graph.CanExecute, PreviewIndex = graph.PreviewIndex,
                InitializationOccurrences = graph.InitializationOccurrences,
                ProtectedInputs = BindProtected(graph.ProtectedInputs, provider, source.BindingId, cancellation) };
        if (document.ProtectedInputs.Any(input => input.Reference.SecretId is null)) document = document with { CanExecute = false };
        if (choice is not null)
        {
            choice.RequireProject(document);
            document = document with { Choice = choice.Proof,
                ReadSet = ConfigurationReadPolicy.Freeze(document.ReadSet.Append(choice.Proof.Source).ToArray()) };
        }
        var configurationContents = configurations.FreezeContents(cancellation);
        return CompiledProjectSnapshot.Persist(blobs, document, resourceContents, configurationContents, cancellation);
    }

    private static void RequireResourceIsolation(SourceResourceTree resource, ProjectConfigMounts configurations)
    {
        var included = resource.IncludedPaths is null ? [resource.Path] :
            resource.IncludedPaths.Select(path => ProjectSubsetPolicy.Combine(resource.Path, path)).ToArray();
        if (configurations.Mounts.Any(mount => included.Any(path => Overlaps(path, mount.Path))))
            throw new IOException("project_resource_configuration_overlap");
    }

    private ResourceOperationLease Hold(string extensionId) => _resources.TryAcquire(Guid.NewGuid(),
        [new("extension:" + extensionId, ResourceClaimMode.Reference), new("settings:host", ResourceClaimMode.Reference),
            new("runtime:payloads", ResourceClaimMode.Reference)]).Lease ?? throw new IOException("project_compiler_resources_unavailable");
    private ProjectCompilerInstallation Installation(string extensionId) => new(_instance, _database, _contracts, _roots, _activator, extensionId);
    private string ProviderId(string consumerId)
    {
        using var root = Hold(consumerId); var consumer = Installation(consumerId);
        return RequireConsumer(consumer).ExtensionId;
    }
    internal static (string ExtensionId, string CompilerId) RequireConsumer(ProjectCompilerInstallation consumer)
    {
        var use = consumer.Manifest.Specialized?.Compiler ?? throw new IOException("project_compiler_declaration_required");
        if (consumer.Metadata.Package.Kind is not (ExtensionPackageKind.DataSpecialized or ExtensionPackageKind.ManagedCode) ||
            consumer.Manifest.Permissions.FileAccess?.Contains("selected-script-root", StringComparer.Ordinal) != true)
            throw new UnauthorizedAccessException("project_compiler_consumer_denied");
        return (use.ExtensionId, use.CompilerId);
    }
    private ImmutableArray<CompiledProjectSecret> BindProtected(ImmutableArray<Extensibility.Compilation.ProjectProtectedInput> inputs,
        ProjectCompilerInstallation provider, Guid binding, CancellationToken cancellation)
    {
        RequireSecretPermission(inputs, provider);
        var store = new SecretFieldStore(_instance, _database, null);
        return inputs.Select(input =>
        {
            var state = store.GetStateAsync(new(provider.Metadata.ExtensionId, binding, input.Key), cancellation).GetAwaiter().GetResult();
            return new CompiledProjectSecret(input.Key, new(state.Revision, state.IsReadable ? state.SecretId : null), input.OccurrenceIds.ToImmutableArray());
        }).ToImmutableArray();
    }
    private static void RequireSecretPermission(ImmutableArray<Extensibility.Compilation.ProjectProtectedInput> inputs, ProjectCompilerInstallation provider)
    {
        if (!inputs.IsEmpty && provider.Manifest.Permissions.SecretAccess?.Contains("selected-binding", StringComparer.Ordinal) != true)
            throw new UnauthorizedAccessException("project_secret_permission_required");
    }
    private static bool Overlaps(string left, string right) => left.Equals(right, StringComparison.OrdinalIgnoreCase) ||
        left.StartsWith(right + "/", StringComparison.OrdinalIgnoreCase) || right.StartsWith(left + "/", StringComparison.OrdinalIgnoreCase);
    internal static void RequireProvider(ProjectCompilerInstallation provider, string compilerId)
    {
        if (provider.Metadata.Package.Kind != ExtensionPackageKind.ManagedCode ||
            !provider.Manifest.Capabilities.Contains("source.compile", StringComparer.Ordinal) ||
            provider.Manifest.Managed?.Compilers?.Contains(compilerId, StringComparer.Ordinal) != true ||
            provider.Manifest.Permissions.FileAccess?.Contains("selected-script-root", StringComparer.Ordinal) != true)
            throw new UnauthorizedAccessException("project_compiler_provider_denied");
    }
}

internal sealed record ProjectEditorContext(Guid BindingId, long BindingRevision, string ExtensionId, string ProviderId,
    string CompilerId, string ScriptName, long SelectionRevision, JsonElement? Selection, bool SourcePreviewAllowed)
{
    public IReadOnlyList<ProjectInputState> ProtectedInputs { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool IsDraft { get; init; }
}
internal sealed record ProjectBindingDraft(DraftBindingIdentity Owner, ConfigurationRevisionBatch? Batch, DraftProjectSecrets? Secrets,
    Guid? CandidateId);
internal sealed record ProjectInputState(string Key, long Revision, bool IsConfigured, bool IsReadable);

internal sealed class ProjectSaveFlights
{
    private static readonly ConditionalWeakTable<InstanceLease, ProjectSaveFlights> Owners = new();
    private readonly object gate = new();
    private readonly Dictionary<Guid, Entry> entries = [];
    internal static ProjectSaveFlights For(InstanceLease lease) => Owners.GetValue(lease, _ => new());

    internal Callback Begin(Guid operation, string subject, string digest)
    {
        lock (gate)
        {
            var entry = Find(operation, subject, digest, active: true);
            if (entry.Closing) throw new IOException("project_operation_settling");
            entry.Active++;
            return new(this, operation, entry);
        }
    }

    internal Closing Close(Guid operation, string subject, string digest)
    {
        Entry entry;
        lock (gate)
        {
            entry = Find(operation, subject, digest, active: false);
            entry.Closing = true; entry.Closers++;
        }
        try { entry.Cancellation.Cancel(); } catch (AggregateException) { }
        return new(this, operation, entry);
    }

    private Entry Find(Guid operation, string subject, string digest, bool active)
    {
        if (entries.TryGetValue(operation, out var entry))
        {
            if (entry.Subject != subject || entry.Digest != digest) throw new Core.Operations.OperationConflictException();
            return entry;
        }
        if (entries.Count >= 128) throw new IOException("project_operations_full");
        entry = new(subject, digest, active); entries.Add(operation, entry); return entry;
    }

    private void Release(Guid operation, Entry entry, bool callback)
    {
        lock (gate)
        {
            if (callback)
            {
                entry.Active--;
                if (entry.Active == 0) entry.Drained.TrySetResult();
            }
            else entry.Closers--;
            if (entry.Active == 0 && entry.Closers == 0)
            { entries.Remove(operation); entry.Cancellation.Dispose(); }
        }
    }

    internal sealed class Entry
    {
        internal string Subject { get; }
        internal string Digest { get; }
        internal int Active { get; set; }
        internal int Closers { get; set; }
        internal bool Closing { get; set; }
        internal CancellationTokenSource Cancellation { get; } = new();
        internal TaskCompletionSource Drained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal Entry(string subject, string digest, bool active)
        {
            Subject = subject; Digest = digest;
            if (!active) Drained.SetResult();
        }
    }

    internal sealed class Callback(ProjectSaveFlights owner, Guid operation, Entry entry) : IDisposable
    {
        private int disposed;
        internal CancellationToken Cancellation => entry.Cancellation.Token;
        public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) owner.Release(operation, entry, true); }
    }

    internal sealed class Closing(ProjectSaveFlights owner, Guid operation, Entry entry) : IDisposable
    {
        private int disposed;
        internal Task DrainAsync(CancellationToken cancellation) => entry.Drained.Task.WaitAsync(cancellation);
        public void Dispose() { if (Interlocked.Exchange(ref disposed, 1) == 0) owner.Release(operation, entry, false); }
    }
}

internal static class ProjectSaveClosure
{
    internal static string Digest(Guid binding, long bindingRevision, long selectionRevision, string consumer, string provider,
        JsonElement selection, IReadOnlyList<ProjectInputIntent>? intents) => Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(new
    {
        format = "nexus.project-save-closure", version = 1, binding, bindingRevision, selectionRevision, consumer, provider, selection,
        protectedInputs = (intents ?? []).OrderBy(intent => intent.Key, StringComparer.Ordinal)
    }, null)));

    internal static bool IsClosed(NexusStateDatabase database, Guid operation, string subject, string digest)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT operation_kind FROM main.operations WHERE operation_id=$id;";
        command.Parameters.AddWithValue("$id", operation.ToString("D"));
        if (command.ExecuteScalar() is not "project.selection.closed") return false;
        return OperationRows.ReadExisting(connection, transaction, Identity(operation, subject, digest))?.Status == "completed";
    }

    internal static void CloseAbsent(NexusStateDatabase database, Guid operation, string subject, string digest, Action requireCurrent)
    {
        database.Write((connection, transaction) =>
        {
            requireCurrent();
            var identity = Identity(operation, subject, digest);
            var accepted = OperationRows.Accept(connection, transaction, identity, DateTimeOffset.UtcNow);
            if (!accepted.IsNew && accepted.Status != "completed") throw new OperationConflictException();
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "UPDATE main.operations SET status='completed' WHERE operation_id=$id;";
            command.Parameters.AddWithValue("$id", operation.ToString("D")); command.ExecuteNonQuery();
            return true;
        }, false);
    }

    private static OperationIdentity Identity(Guid operation, string subject, string digest) => new(operation, subject, digest, "project.selection.closed");
}

internal sealed record ProjectSaveOutcome(string Outcome, Core.Configuration.ConfigurationSaveResult? Saved);

[SupportedOSPlatform("windows")]
internal static class ProjectInputStates
{
    internal static ProjectInputState[] Read(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, string provider, Guid binding)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT operation_id FROM main.extension_documents WHERE extension_id=$provider AND name=$name;";
        command.Parameters.AddWithValue("$provider", provider);
        command.Parameters.AddWithValue("$name", ProjectChoicePublication.Name(binding));
        var store = new SecretFieldStore(instance, database, null);
        if (command.ExecuteScalar() is not string operation)
        {
            using var published = connection.CreateCommand();
            published.CommandText = """
                SELECT f.field FROM main.secrets f WHERE f.owner_kind='extension' AND f.owner_id=$provider AND f.subject_id=$binding
                AND EXISTS (SELECT 1 FROM main.operations o WHERE o.operation_kind=$kind AND o.status='completed'
                AND o.subject_id='extension/' || f.owner_id || '/' || f.subject_id || '/' || f.field) ORDER BY f.field;
                """;
            published.Parameters.AddWithValue("$provider", provider);
            published.Parameters.AddWithValue("$binding", binding.ToString("D"));
            published.Parameters.AddWithValue("$kind", DraftProjectSecrets.PublicationKind);
            using var reader = published.ExecuteReader();
            var states = new List<ProjectInputState>();
            while (reader.Read()) states.Add(Read(reader.GetString(0)));
            return states.ToArray();
        }
        var source = SecretDocumentRows.Find(connection, null, Guid.ParseExact(operation, "D")) ?? throw new IOException("project_secret_state_unbound");
        if (source.ProjectChoice?.Change.Address != ProjectChoiceStore.Address(binding) || source.ExtensionId != provider ||
            source.Name != ProjectChoicePublication.Name(binding))
            throw new IOException("project_secret_state_unbound");
        _ = SecretDocumentRows.ReadCommit(connection, null, source);
        return source.Secrets.Select(input =>
        {
            if (input.SubjectId != binding) throw new IOException("project_secret_state_unbound");
            return Read(input.Field);
        }).ToArray();
        ProjectInputState Read(string name)
        {
            var state = store.GetStateAsync(new(provider, binding, name), default).GetAwaiter().GetResult();
            return new(name, state.Revision, state.IsConfigured, state.IsReadable);
        }
    }
}
