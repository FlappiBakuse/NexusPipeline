using NexusPipeline.Platform.Composition;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage.Recovery;
using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Settings;

namespace NexusPipeline.Platform.Extensions;

internal sealed record AdapterPlanSource(IReadOnlyList<ConfigurationRevision> Configurations,
    AdapterDiscovery Discovery, ExecutionAdapter Descriptor, ExecutionPlanExtensionLocksItem Lock,
    IReadOnlyDictionary<string, byte[]> Inputs)
{
    internal ImmutableArray<ExecutionPlanExtensionLocksItem> CompilerLocks { get; init; } = [];
    internal bool ExclusiveProgram { get; init; }
    internal bool ExclusiveProgramInUserSession { get; init; }
    internal ExecutionProviderUse? ExecutionProvider { get; init; }
}

[SupportedOSPlatform("windows")]
internal sealed class TaskAdapterService : ITaskAdapterPort
{
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly InstanceLease _lease;
    private readonly ResourceLeaseManager _resources;
    private readonly ContractReader _contracts;
    private readonly PayloadApplyRoots _roots;
    private readonly ExtensionActivator _activator;
    private readonly SecretAccessPolicy _secrets;
    private readonly AdapterObserver _observer;
    private readonly ProjectCompilationService _compilation;

    internal TaskAdapterService(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ResourceLeaseManager resources, ContractReader contracts, PayloadApplyRoots roots,
        ExtensionActivator activator, SecretAccessPolicy secrets)
    {
        lease.VerifyHeld(instance); lease.RequireExtensionActivator(activator, resources);
        secrets.RequireOwner(instance, database, lease, resources);
        _instance = instance; _database = database; _lease = lease; _resources = resources;
        _contracts = contracts; _roots = roots; _activator = activator; _secrets = secrets;
        _observer = new(instance, database, lease, resources, contracts, roots, activator, secrets);
        _compilation = new(instance, database, lease, resources, contracts, roots, activator, null);
    }

    internal void RequireOwner(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease, ResourceLeaseManager resources)
    {
        if (!ReferenceEquals(instance, _instance) || !ReferenceEquals(database, _database) || !ReferenceEquals(lease, _lease) ||
            !ReferenceEquals(resources, _resources)) throw new IOException("adapter_service_owner_unbound");
        _lease.VerifyHeld(_instance); _lease.RequireExtensionActivator(_activator, _resources);
    }

    public async ValueTask<AdapterDiscovery> DiscoverAsync(string serverSubject, AdapterSelection selection, CancellationToken cancellationToken, Action? requireCaller)
    {
        RequireSubject(serverSubject);
        using var source = new ResolvedAdapterSelection(_instance, _database, _lease, _resources, _contracts, _roots, selection, requireCaller: requireCaller, actualRoot: null, draft: null);
        return await DiscoverAsync(source, cancellationToken).ConfigureAwait(false);
    }

    internal async ValueTask<AdapterDiscovery> DiscoverDraftAsync(string serverSubject, Guid bindingId, DraftBindingIdentity owner,
        BindingDrafts drafts, Guid candidateId, Guid operationId, CancellationToken cancellationToken, Action requireCaller)
    {
        RequireSubject(serverSubject); requireCaller();
        var batch = _lease.IsSimulation ? drafts.PeekNative(candidateId, serverSubject, bindingId, owner) :
            drafts.ReadNative(candidateId, serverSubject, bindingId, owner);
        var catalog = new AutomationDefinitionStore(_database).Read();
        var binding = DraftBindingOwner.Resolve(catalog, bindingId, owner);
        var script = catalog.Scripts.Single(item => item.Id == owner.ScriptId);
        var next = BindingConfigurationSource.Apply(new(_instance, _contracts), binding, script,
            batch.Changes.Single(change => change.Address.ResourceId == BindingConfigurationSource.ResourceId).Tree);
        script = BindingScriptSource.Resolve(script, next);
        var extension = script.ExtensionId ?? throw new ConfigurationException("configuration_edit_adapter_unavailable");
        var installedRevision = _lease.IsSimulation ? ResolvedAdapterSelection.SimulationInstallation(_lease, _database, _contracts, _roots, extension).Revision :
            (new ExtensionInstallations(_database, _contracts, _roots).ReadRuntime(extension)?.Metadata.Revision
                ?? throw new ConfigurationException("configuration_edit_adapter_unavailable"));
        var selection = new AdapterSelection(operationId, bindingId, binding.Revision, extension, installedRevision,
            script.AdapterResources.Select(item => new AdapterResourceSelection(item.ResourceId, 1, item.RelativePath)).ToImmutableArray(), default);
        using var source = new ResolvedAdapterSelection(_instance, _database, _lease, _resources, _contracts, _roots, selection,
            requireCaller: requireCaller, draft: new(owner, batch, null, default), actualRoot: null);
        return await DiscoverAsync(source, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<AdapterDiscovery> DiscoverAsync(ResolvedAdapterSelection source, CancellationToken cancellationToken)
    {
        if (source.IsSimulation)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!source.Selection.ConfigurationIntents.IsDefaultOrEmpty) throw new IOException("adapter_configuration_intent_phase_invalid");
            var resource = source.Resources.SingleOrDefault(item => item.ResourceId == DebugAdapterConfiguration.ResourceId);
            var simulated = AdapterTaskPolicy.Freeze(DebugAdapterConfiguration.Tasks(source.Script, DebugAdapterConfiguration.IsSample(source.Script) &&
                DebugAdapterConfiguration.ReadFlag(resource?.Value)));
            source.RequireCurrent();
            return new(source.Stamp, simulated, []) { Coverage = new(simulated.Count(task => task.IsSelected && task.IsEnabled &&
                task.WorkflowRole == AdapterWorkflowRole.Business), 0, 0, false) };
        }
        var response = await PrepareAsync(source, "discover", cancellationToken).ConfigureAwait(false);
        var tasks = response.Tasks!.Select(TaskAdapterProtocol.ReadTask).ToImmutableArray();
        tasks = AdapterTaskPolicy.Freeze(tasks);
        var diagnostics = Diagnostics(response);
        var selected = tasks.Where(task => task.IsSelected && task.IsEnabled && task.WorkflowRole == AdapterWorkflowRole.Business).ToArray();
        return new(source.Stamp, tasks, diagnostics)
        {
            Coverage = new(selected.Length, selected.Count(task => task.Projection is not null), selected.Count(task => task.IsRetrySafe),
                diagnostics.Any(item => item.Severity == AdapterDiagnosticSeverity.Blocking)),
            GamePathCheck = source.CheckGamePath()
        };
    }

    public async ValueTask<AdapterConfigurationProposal> ProposeConfigurationAsync(string serverSubject, AdapterSelection selection, CancellationToken cancellationToken, Action? requireCaller)
    {
        RequireSubject(serverSubject);
        using var source = new ResolvedAdapterSelection(_instance, _database, _lease, _resources, _contracts, _roots, selection, requireCaller: requireCaller, actualRoot: null, draft: null);
        var response = await PrepareConfigurationAsync(source, cancellationToken).ConfigureAwait(false);
        var patches = (response.ConfigPatches ?? []).Select(ConfigurationPatchReader.Decode).ToImmutableArray();
        var diagnostics = Diagnostics(response);
        return new(source.Stamp, patches, diagnostics, ProposalDigest(source.Stamp, patches, diagnostics));
    }

    private ValueTask<TaskAdapter> PrepareAsync(ResolvedAdapterSelection source, string phase, CancellationToken cancellationToken)
        => new AdapterPreparation(_database, _activator, _secrets, _compilation, new(_instance, _contracts)).ExecuteAsync(source, phase, cancellationToken, null);

    private async ValueTask<TaskAdapter> PrepareConfigurationAsync(ResolvedAdapterSelection source, CancellationToken cancellationToken)
    {
        if (source.IsSimulation)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var intents = new AdapterPreparation(_database, _activator, _secrets, _compilation, new(_instance, _contracts)).Intents(source);
            var proposal = new TaskAdapter
            {
                Format = "nexus.task.adapter", Version = 1, Direction = "response", Phase = "configuration",
                ExtensionId = source.Selection.ExtensionId, OperationId = source.Selection.OperationId.ToString("D"), ConfigPatches = intents
            };
            if (intents.Count != 0 || !DebugAdapterConfiguration.IsSample(source.Script)) return proposal;
            var resource = source.Resources.Single();
            if (resource.Value is not { ValueKind: JsonValueKind.Object } value ||
                !value.TryGetProperty(DebugAdapterConfiguration.Field, out var current) || current.ValueKind != JsonValueKind.False) return proposal;
            return proposal with { ConfigPatches = [new()
            {
                Format = "nexus.config.patch", Version = 1, OperationId = source.Selection.OperationId.ToString("D"),
                ResourceId = resource.ResourceId, SourceSha256 = resource.Sha256, ExpectedRevision = resource.Revision!.Value,
                Edits = [new() { Selector = ConfigurationSelectorProtocol.Write(DebugAdapterConfiguration.Selector, false),
                    Expected = current, ExpectedExists = true, Value = JsonSerializer.SerializeToElement(true) }]
            }] };
        }
        var response = await PrepareAsync(source, "configuration", cancellationToken).ConfigureAwait(false);
        var patch = source.ProposeGamePathRepair();
        var patches = response.ConfigPatches ?? [];
        return patch is null || patches.Any(item => item.ResourceId == patch.ResourceId)
            ? response : response with { ConfigPatches = [.. patches, patch] };
    }

    private static ImmutableArray<AdapterDiagnostic> Diagnostics(TaskAdapter response) => (response.Diagnostics ?? [])
        .Select(item => new AdapterDiagnostic(item.Code, item.ResourceId, item.Severity switch
        {
            "info" => AdapterDiagnosticSeverity.Information, "warning" => AdapterDiagnosticSeverity.Warning,
            "blocking" => AdapterDiagnosticSeverity.Blocking, _ => throw new IOException("adapter_diagnostic_severity_invalid")
        })).ToImmutableArray();

    private static void RequireSubject(string subject)
    {
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > 256 || subject.Any(char.IsControl))
            throw new ArgumentException("adapter_subject_invalid");
    }

    internal AdapterPlanSource CaptureForPlan(ExecutionSelectionItem item, ResourceOperationLease? actualRoot, bool initialize)
    {
        if (_resources.ReadConfigurationRecovery(item.Binding.Id) is { } recoveryIssue) throw new IOException(recoveryIssue);
        var script = item.Script;
        if (script.AdapterResources.IsEmpty || script.ExtensionId is null) throw new IOException("execution_adapter_declaration_required");
        var installed = new ExtensionInstallations(_database, _contracts, _roots).ReadRuntime(script.ExtensionId)
            ?? throw new IOException("execution_extension_adapter_unavailable");
        var revisions = new ProfileSnapshotService.Revisions(_instance, _database, _contracts);
        var selection = new AdapterSelection(actualRoot?.OperationId ?? Guid.NewGuid(), item.Binding.Id, item.Binding.Revision,
            script.ExtensionId, installed.Metadata.Revision, script.AdapterResources.OrderBy(resource => resource.DeclarationIndex)
                .Select(resource => new AdapterResourceSelection(resource.ResourceId,
                    AdapterConfigurationPolicy.RequireSaved(item.Binding, script, resource, revisions).Revision, resource.RelativePath)).ToImmutableArray(), default);
        using var source = new ResolvedAdapterSelection(_instance, _database, _lease, _resources, _contracts, _roots, selection, actualRoot, null, null);
        return CapturePlanAsync(source, default, initialize).GetAwaiter().GetResult();
    }

    private ValueTask<AdapterPlanSource> CapturePlanAsync(ResolvedAdapterSelection source, CancellationToken cancellation, bool initialize)
        => _activator.RequirePublishedRuntime(source.Selection.ExtensionId).InvokeAdapterAsync(source.Root, source.RequireCurrent,
            async (executor, requireCurrent) =>
            {
                void Current() { source.RequireCurrent(); requireCurrent(); }
                using var grant = _secrets.EnterSelectedBinding(source.Root, source.Selection.BindingId, source.Selection.ExtensionId, Current);
                if (!executor.UsesCompilation)
                {
                    if (initialize) throw new IOException("execution_initialization_unavailable");
                    return Capture(source, executor, null, Current, source.RequireLive, cancellation, false);
                }
                return await _compilation.UseSavedAsync(source.Selection.BindingId, source.Selection.ExpectedBindingRevision,
                    source.Selection.ExtensionId, source.RequireLive, (snapshot, current, live) =>
                    {
                        if (!snapshot.Value.CanExecute) throw new IOException("execution_compilation_readonly");
                        var result = Capture(source, executor, snapshot, current, live, cancellation, initialize);
                        Current(); return ValueTask.FromResult(result);
                    }, cancellation, source.Root).ConfigureAwait(false);
            });

    private AdapterPlanSource Capture(ResolvedAdapterSelection source, TaskAdapterExecutor executor, CompiledProjectSnapshot? snapshot,
        Action current, Action live, CancellationToken cancellation, bool initialize)
    {
        var identity = new TaskMessageIdentity(source.Selection.ExtensionId, source.Selection.OperationId, "discover", null, null, null);
        var blobs = new RuntimePayloadStore(_instance, _contracts);
        using var compiled = snapshot is null ? null : new CompiledAdapterInput(blobs, snapshot, live);
        if (snapshot is not null) source.BindCompilation(snapshot.Document.Sha256);
        var response = initialize ? null : executor.Execute(JsonSerializer.SerializeToUtf8Bytes(new TaskAdapter
        {
            Format = "nexus.task.adapter", Version = 1, Direction = "request", Phase = "discover", ExtensionId = identity.ExtensionId,
            OperationId = identity.OperationId.ToString("D"), Resources = source.Resources, Compiled = compiled?.Wire
        }), identity, cancellation, compiled, source.ReadSources(executor, cancellation));
        var original = executor.ReadInputs();
        var manifest = executor.Manifest;
        var manifestHash = executor.ManifestSha256; var scriptHash = executor.ScriptSha256;
        if (manifestHash != source.Installed.Package.ManifestSha256) throw new IOException("execution_adapter_manifest_unbound");
        var installation = blobs.PersistPlan(source.Installed.ExecutionReceiptBytes());
        var descriptor = new ExecutionAdapter
        {
            InstalledRevision = source.Installed.Revision, InstalledJournalId = source.Installed.InstallOperationId.ToString("D"),
            InstalledFootprint = new() { RelativePath = installation.RelativePath,
                SizeBytes = installation.SizeBytes, Sha256 = installation.Sha256 },
            Manifest = new() { RelativePath = $"blobs/content/{manifestHash}.bin", SizeBytes = original.Manifest.LongLength, Sha256 = manifestHash },
            Script = new() { RelativePath = $"blobs/content/{scriptHash}.bin", SizeBytes = original.Script.LongLength, Sha256 = scriptHash },
            Resources = source.Stamp.Resources.Select(resource => new ExecutionAdapterResource
                { ResourceId = resource.ResourceId, RelativePath = resource.RelativePath, Revision = resource.Revision, Sha256 = resource.Sha256 }).ToArray(),
            Compiled = snapshot is null ? null : new() { RelativePath = snapshot.Document.RelativePath, SizeBytes = snapshot.Document.SizeBytes, Sha256 = snapshot.Document.Sha256 },
            SourceFiles = source.FreezeSources(cancellation),
            CompiledProvider = snapshot?.Value.Provider.Installed.ExtensionId,
            CompiledResources = snapshot?.Value.ReadSet.Select(item => item.Address.ResourceId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
        };
        var tasks = initialize ? ImmutableArray<AdapterTask>.Empty :
            AdapterTaskPolicy.Freeze(response!.Tasks!.Select(TaskAdapterProtocol.ReadTask).ToImmutableArray());
        if (initialize)
        {
            if (snapshot is null || snapshot.Value.InitializationOccurrences.IsDefaultOrEmpty || manifest.Specialized?.ExecutionProvider is null)
                throw new IOException("execution_initialization_unavailable");
            tasks = AdapterTaskPolicy.Freeze(snapshot.Value.InitializationOccurrences.Select(id =>
                new AdapterTask(id, id, true, true, [], false, AdapterWorkflowRole.Technical)).ToImmutableArray());
        }
        var diagnostics = response is null ? ImmutableArray<AdapterDiagnostic>.Empty : Diagnostics(response);
        var result = new AdapterPlanSource(source.Configurations, new(source.Stamp, tasks, diagnostics), descriptor,
            new() { ExtensionId = identity.ExtensionId, PackageVersion = source.Installed.Package.PackageVersion, SdkVersion = manifest.SdkVersion,
                ContractFingerprint = manifest.ContractFingerprint, ManifestSha256 = manifestHash, PackageSha256 = source.Installed.Package.ArchiveSha256 },
            new Dictionary<string, byte[]> { [manifestHash] = original.Manifest, [scriptHash] = original.Script })
            { ExecutionProvider = manifest.Specialized?.ExecutionProvider, ExclusiveProgram = manifest.Specialized?.ExclusiveProgram == true,
                ExclusiveProgramInUserSession = manifest.Specialized?.ExclusiveProgramInUserSession == true };
        if (snapshot is not null)
        {
            var provider = snapshot.Value.Provider;
            result = result with { CompilerLocks = [new() { ExtensionId = provider.Installed.ExtensionId, PackageVersion = provider.Installed.Package.PackageVersion,
                SdkVersion = SdkIdentity.Version, ContractFingerprint = SdkIdentity.ContractFingerprint,
                ManifestSha256 = provider.Manifest.Sha256, PackageSha256 = provider.Installed.Package.ArchiveSha256 }] };
        }
        current(); return result;
    }

    private static string Digest(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    public ValueTask<ImmutableArray<AdapterTaskObservation>> ObserveAsync(FrozenAdapterAttempt attempt, CancellationToken cancellationToken)
    {
        _ = AdapterSelectionPolicy.Freeze(attempt);
        throw new UnauthorizedAccessException("adapter_attempt_invocation_required");
    }

    public ValueTask<ImmutableArray<string>> SelectRetryAsync(FrozenAdapterRetry retry, CancellationToken cancellationToken)
    {
        _ = AdapterSelectionPolicy.Freeze(retry);
        throw new UnauthorizedAccessException("adapter_attempt_invocation_required");
    }

    internal ValueTask<(BlobReference Reference, ImmutableArray<AdapterTaskObservation> Observations)?> ObserveOwnedAsync(
        AcceptedExecutionAdmission accepted, StepEvidenceBinding binding, RawOutputReference rawOutput, Action requireActualStep)
        => _observer.ObserveOwnedAsync(accepted, binding, rawOutput, requireActualStep);

    internal async ValueTask<bool> IsLaunchAvailableAsync(AcceptedExecutionAdmission accepted, ExecutionPlanStep step,
        CancellationToken cancellation)
    {
        accepted.Prepared.RequireLive();
        var plan = accepted.Prepared.Total.Plan.ReadWire();
        var bundle = new ExecutionJudgementInputs(_instance, _contracts).ReadBundle(plan);
        var source = bundle.Bindings.SingleOrDefault(binding => binding.Id == step.BindingId)?.Source;
        try
        {
            if (step.ExclusiveProgramInUserSession == true)
                NexusPipeline.Platform.Processes.ExclusiveProgramAdmission.RequireStopped(step.ExecutablePath, inUserSession: true);
            if (source is null) return true;
            var script = BindingSourceCodec.Resolve(bundle, step);
            var discovery = new ScriptSourceService(_instance, _database, _lease, _resources, _contracts, _roots, _activator);
            return await discovery.UseAsync(Guid.NewGuid(), step.ExtensionId!, step.Adapter!.InstalledRevision,
                step.WorkingDirectory, accepted.Prepared.RequireLive, cancellation,
                (result, _) => result.Candidates!.Any(candidate =>
                    (candidate.CandidateId == source.CandidateId || candidate.RunIdentity == source.CandidateId) &&
                    candidate.Executable.Equals(source.Executable.Relative, StringComparison.OrdinalIgnoreCase) &&
                    candidate.Arguments.SequenceEqual(source.Arguments) &&
                    candidate.LogPaths.SequenceEqual(source.LogPaths.Select(path => path.Relative), StringComparer.OrdinalIgnoreCase) &&
                    candidate.Resources.Count == script.AdapterResources.Count &&
                    script.AdapterResources.All(declaration => candidate.Resources.Any(resource =>
                        resource.ResourceId == declaration.ResourceId && resource.Syntax == declaration.Syntax &&
                        resource.Path.Equals(source.ConfigurationPaths[checked((int)declaration.DeclarationIndex)].Relative,
                            StringComparison.OrdinalIgnoreCase)))), owner: accepted.Root, edit: false).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or
            DecoderFallbackException or Jint.Runtime.JavaScriptException) { return false; }
    }

    public async ValueTask<AdapterRepairPreview> PreviewRepairAsync(string serverSubject, AdapterSelection selection,
        int candidateIndex, string expectedProposalDigest, CancellationToken cancellationToken, Action? requireCaller)
    {
        requireCaller?.Invoke();
        selection = RepairSelection(serverSubject, selection, candidateIndex, expectedProposalDigest);
        using var source = new ResolvedAdapterSelection(_instance, _database, _lease, _resources, _contracts, _roots, selection, null, requireCaller, null);
        using var prepared = await PrepareRepairAsync(serverSubject, source, candidateIndex, expectedProposalDigest, cancellationToken).ConfigureAwait(false);
        source.RequireCurrent();
        return new(source.Stamp, candidateIndex, expectedProposalDigest, prepared.Digest, prepared.Bytes.Length, prepared.HasChanges);
    }

    public async ValueTask<ConfigurationSaveResult> ApplyRepairAsync(string serverSubject, AdapterSelection selection,
        int candidateIndex, string expectedProposalDigest, DateTimeOffset acceptedAt, CancellationToken cancellationToken, Action? requireCaller)
    {
        requireCaller?.Invoke();
        selection = RepairSelection(serverSubject, selection, candidateIndex, expectedProposalDigest);
        using var root = RepairRoot(selection);
        var revisions = new ProfileSnapshotService.Revisions(_instance, _database, _contracts);
        var replay = revisions.LookupSource(selection.OperationId, serverSubject,
            selection.Resources.Select(resource => new ConfigurationAddress(selection.BindingId, resource.ResourceId)).ToArray(),
            RepairDigest(selection, candidateIndex, expectedProposalDigest));
        if (replay is not null) return replay;
        using var source = new ResolvedAdapterSelection(_instance, _database, _lease, _resources, _contracts, _roots, selection, root, requireCaller, null);
        using var prepared = await PrepareRepairAsync(serverSubject, source, candidateIndex, expectedProposalDigest, cancellationToken).ConfigureAwait(false);
        using var held = root.Borrow(_resources, prepared.Operation.OperationId, ProfileSnapshotService.Revisions.Claims(prepared.Change.Address));
        source.RequireCurrent();
        return revisions.CommitPatch(prepared, acceptedAt, cancellationToken, source.RequireCurrent);
    }

    private async ValueTask<DocumentPatch> PrepareRepairAsync(string subject, ResolvedAdapterSelection source,
        int index, string expected, CancellationToken cancellationToken)
    {
        var response = await PrepareConfigurationAsync(source, cancellationToken).ConfigureAwait(false);
        var patches = (response.ConfigPatches ?? []).Select(ConfigurationPatchReader.Decode).ToImmutableArray();
        var diagnostics = Diagnostics(response);
        if (ProposalDigest(source.Stamp, patches, diagnostics) != expected || index >= patches.Length)
            throw new IOException("adapter_repair_proposal_changed");
        var patch = patches[index];
        var script = new AutomationDefinitionStore(_database).Read().Scripts.Single(item => item.ExtensionId == source.Selection.ExtensionId &&
            item.Id == source.Configurations.Single(configuration => configuration.Address.ResourceId == patch.Binding.ResourceId).ScriptId);
        var declaration = script.AdapterResources.Single(item => item.ResourceId == patch.Binding.ResourceId);
        var saved = source.Configurations.Single(item => item.Address.ResourceId == declaration.ResourceId);
        var entry = saved.Tree.Entries.Single(item => item.Kind == FileObjectKind.File && item.RelativePath == declaration.RelativePath);
        if (patch.Binding.OperationId != source.Selection.OperationId || patch.Binding.Revision != saved.Revision || patch.Binding.SourceSha256 != entry.Sha256)
            throw new IOException("adapter_repair_resource_unbound");
        if (declaration.Syntax == ConfigurationSyntax.Opaque) throw new ConfigurationException("configuration_syntax_unsupported");
        using var input = new ProfileSnapshotService.Revisions(_instance, _database, _contracts).OpenSavedFile(saved, entry);
        var prepared = ConfigurationDocument.PreparePatch(input, saved, entry, source.Selection.ExpectedBindingRevision, subject,
            declaration.Syntax, declaration.Access, patch, RepairDigest(source.Selection, index, expected));
        try
        {
            if (source.IsSimulation)
            {
                source.RequireCurrent();
                return prepared;
            }
            var resources = source.Resources.Select(resource => resource.ResourceId != saved.Address.ResourceId ? resource :
                TaskResourceValue.Create(source.Selection.OperationId, resource.ResourceId, saved.Revision,
                    prepared.Digest, prepared.Bytes, declaration.Syntax) with
                { RelativePath = resource.RelativePath, SourcePath = resource.SourcePath }).ToArray();
            var checkedCandidate = await new AdapterPreparation(_database, _activator, _secrets, _compilation, new(_instance, _contracts))
                .ExecuteAsync(source, "discover", cancellationToken, resources).ConfigureAwait(false);
            if (Diagnostics(checkedCandidate).Any(item => item.Severity == AdapterDiagnosticSeverity.Blocking &&
                (item.ResourceId is null || item.ResourceId == saved.Address.ResourceId)))
                throw new IOException("adapter_repair_candidate_blocked");
            source.RequireCurrent();
            return prepared;
        }
        catch
        {
            prepared.Dispose();
            throw;
        }
    }

    private AdapterSelection RepairSelection(string subject, AdapterSelection selection, int index, string digest)
    {
        RequireSubject(subject); selection = AdapterSelectionPolicy.Freeze(selection);
        if (index is < 0 or > 255 || !FileTreePolicy.Digest(digest)) throw new ArgumentException("adapter_repair_selection_invalid");
        _lease.VerifyHeld(_instance); return selection;
    }

    private ResourceOperationLease RepairRoot(AdapterSelection selection)
    {
        var claims = new List<ResourceClaim>
        {
            new("automation:definitions", ResourceClaimMode.Reference), new("settings:host", ResourceClaimMode.Reference),
            new("runtime:payloads", ResourceClaimMode.Reference), new("extension:" + selection.ExtensionId, ResourceClaimMode.Reference)
        };
        claims.AddRange(selection.Resources.Select(resource => new ResourceClaim(
            ProfileSnapshotService.Revisions.ResourceKey(new(selection.BindingId, resource.ResourceId)), ResourceClaimMode.Mutation)));
        return _resources.TryAcquire(selection.OperationId, claims).Lease ?? throw new ConfigurationException("configuration_resource_conflict");
    }
    private static string RepairDigest(AdapterSelection selection, int index, string digest) => Digest(BoundedJson.Serialize(new
        { format = "nexus.adapter.repair", version = 1, selection, index, digest }, null));
    private static string ProposalDigest(AdapterSourceStamp source, ImmutableArray<ConfigurationPatchRequest> patches,
        ImmutableArray<AdapterDiagnostic> diagnostics) => Digest(BoundedJson.Serialize(new
        { format = "nexus.adapter.configuration-proposal", version = 1, source, patches, diagnostics }, null));
}
