using System.Collections.Immutable;
using System.Reflection.PortableExecutable;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
internal sealed class ResolvedAdapterSelection : IDisposable
{
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly InstanceLease _lease;
    private readonly ContractReader _contracts;
    private readonly PayloadApplyRoots _roots;
    private readonly ExtensionInstalledMetadata? _installed;
    private bool _disposed;
    private SelectedProjectSource? _source;
    private readonly ResourceLeaseManager _manager;
    private readonly IDisposable _rootOwnership;
    private readonly Action _requireCaller;
    private readonly ProjectBindingDraft? _draft;
    internal bool IsDraft => _draft is not null;
#if NEXUS_FAST_BUILD
    internal FastExtensionPayload? Development => FastExtensionPayloads.ForApplication(_roots.HostPayloadRoot, _contracts)
        .GetValueOrDefault(Selection.ExtensionId);
#endif
    internal ExtensionInstalledMetadata Installed => _installed ?? throw Invalid();
    internal bool IsSimulation => _lease.IsSimulation;
    internal AutomationScript Script { get; }
    internal IReadOnlyList<ConfigurationRevision> Configurations { get; }
    internal AdapterSelection Selection { get; }
    internal ResourceOperationLease Root { get; }
    internal AdapterSourceStamp Stamp { get; private set; }
    internal ImmutableArray<TaskDefinitionsResource> Resources { get; }

    internal string CheckGamePath()
    {
        var (resource, selector, expected, actual, _) = GamePathConfiguration();
        if (selector is null) return "notApplicable";
        if (resource is null || expected is null || actual.ValueKind != JsonValueKind.String ||
            string.IsNullOrWhiteSpace(actual.GetString())) return "unverified";
        return SameGamePath(actual.GetString()!, expected) ? "matches" : "mismatch";
    }

    internal ConfigPatch? ProposeGamePathRepair()
    {
        if (!Selection.ConfigurationIntents.IsDefaultOrEmpty) return null;
        var (resource, selector, expected, actual, exists) = GamePathConfiguration();
        if (resource is null || selector is null || expected is null || resource.Revision is not { } revision ||
            actual.ValueKind is not (JsonValueKind.Null or JsonValueKind.String) ||
            actual.ValueKind == JsonValueKind.String && SameGamePath(actual.GetString()!, expected)) return null;
        return new ConfigPatch
        {
            Format = "nexus.config.patch", Version = 1, OperationId = Selection.OperationId.ToString("D"),
            ResourceId = resource.ResourceId, SourceSha256 = resource.Sha256, ExpectedRevision = revision,
            Edits = [new ConfigPatchEditsItem
            {
                Selector = ConfigurationSelectorProtocol.Write(new(selector.Select(field =>
                    (ConfigurationSelectorStep)new ConfigurationProperty(field)).ToImmutableArray()), false),
                Expected = actual, ExpectedExists = exists, Value = JsonSerializer.SerializeToElement(expected)
            }]
        };
    }

    private (TaskDefinitionsResource? Resource, IReadOnlyList<string>? Selector, string? BoundPath, JsonElement Actual, bool Exists)
        GamePathConfiguration()
    {
        RequireCurrent();
        var installed = new ExtensionInstallations(_database, _contracts, _roots).ReadRuntime(Selection.ExtensionId)
            ?? throw Invalid();
        var policy = ExtensionDetailsReader.ReadListing(installed).Specialized?.InstancePolicy;
        if (policy?.GamePathResource is null || policy.GamePathSelector is not { } selector) return default;
        var resource = Resources.SingleOrDefault(item => item.ResourceId == policy.GamePathResource);
        var (_, script) = ReadDefinitions();
        if (script.Target?.Pc is not { } pc || resource?.Value is not { } value)
            return (resource, selector, null, default, false);
        var root = new AutomationDefinitionStore(_database).Read().Roots.Single(item => item.Id == pc.ReadyExecutable.RootId);
        string expected;
        try
        {
            expected = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(root.Path, pc.ReadyExecutable.RelativePath));
            using var image = File.OpenRead(expected);
            using var executable = new PEReader(image);
            var flags = executable.PEHeaders.CoffHeader.Characteristics;
            if (executable.PEHeaders.PEHeader is null || !flags.HasFlag(Characteristics.ExecutableImage) ||
                flags.HasFlag(Characteristics.Dll)) return (resource, selector, null, default, false);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or BadImageFormatException)
        { return (resource, selector, null, default, false); }
        for (var index = 0; index < selector.Count; index++)
        {
            if (value.ValueKind != JsonValueKind.Object) return (resource, selector, null, default, false);
            if (!value.TryGetProperty(selector[index], out value))
                return index == selector.Count - 1
                    ? (resource, selector, expected, JsonSerializer.SerializeToElement<object?>(null), false)
                    : (resource, selector, null, default, false);
        }
        return (resource, selector, expected, value, true);
    }

    private static bool SameGamePath(string actual, string expected)
    {
        try { return StringComparer.OrdinalIgnoreCase.Equals(PhysicalPathPolicy.NormalizeSyntax(actual), expected); }
        catch (Exception error) when (error is IOException or ArgumentException) { return false; }
    }

    internal ResolvedAdapterSelection(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ResourceLeaseManager resources, ContractReader contracts, PayloadApplyRoots roots, AdapterSelection selection,
        ResourceOperationLease? actualRoot, Action? requireCaller, ProjectBindingDraft? draft)
    {
        _manager = resources;
        _draft = draft;
        Selection = AdapterSelectionPolicy.Freeze(selection);
        _instance = instance; _database = database; _lease = lease; _contracts = contracts; _roots = roots;
        _requireCaller = requireCaller ?? (() => { }); _requireCaller();
        lease.VerifyHeld(instance);
        if (draft is null && resources.ReadConfigurationRecovery(Selection.BindingId) is { } recoveryIssue)
            throw new IOException(recoveryIssue);
        var claims = new List<ResourceClaim>
        {
            new("automation:definitions", ResourceClaimMode.Reference), new("runtime:payloads", ResourceClaimMode.Reference),
            new("settings:host", ResourceClaimMode.Reference), new("extension:" + selection.ExtensionId, ResourceClaimMode.Reference)
        };
        claims.AddRange(selection.Resources.Select(resource => new ResourceClaim(
            ProfileSnapshotService.Revisions.ResourceKey(new(selection.BindingId, resource.ResourceId)), ResourceClaimMode.Reference)));
        if (actualRoot is null)
        {
            Root = resources.TryAcquire(selection.OperationId, claims).Lease ?? throw new IOException("adapter_resources_unavailable");
            _rootOwnership = Root;
        }
        else
        {
            _rootOwnership = actualRoot.Borrow(resources, selection.OperationId, claims); Root = actualRoot;
        }
        try
        {
            var (binding, script) = ReadDefinitions();
            Script = script;
            AutomationAdapterPolicy.Validate(script);
            if (script.AdapterResources.Length != selection.Resources.Length || selection.Resources.Any(selected =>
                !script.AdapterResources.Any(declared => declared.ResourceId == selected.ResourceId && declared.RelativePath == selected.RelativePath))) throw Invalid();
            if (!IsSimulation)
            {
                var installed = new ExtensionInstallations(database, contracts, roots).ReadRuntime(selection.ExtensionId) ?? throw Invalid();
                if (!installed.Metadata.IsInstalled || IsDraft && installed.Metadata.Package.Kind != ExtensionPackageKind.DataSpecialized ||
                    installed.Metadata.Package.Kind is not (ExtensionPackageKind.DataSpecialized or ExtensionPackageKind.ManagedCode)) throw Invalid();
                Automation.SpecializedScriptPolicy.Require(script, ExtensionDetailsReader.ReadListing(installed));
                _installed = installed.Metadata;
            }
            var (installedRevision, manifestDigest) = IsSimulation ? SimulationInstallation(lease, database, contracts, roots, selection.ExtensionId) :
                (Installed.Revision, Installed.Package.ManifestSha256);
            if (installedRevision != selection.ExpectedInstalledRevision) throw Invalid();
            var configurations = new List<ConfigurationRevision>();
            var inputs = ImmutableArray.CreateBuilder<TaskDefinitionsResource>();
            var stamps = ImmutableArray.CreateBuilder<AdapterResourceStamp>();
            var blobs = new RuntimePayloadStore(instance, contracts);
            var revisions = new ProfileSnapshotService.Revisions(instance, database, contracts);
            long total = 0;
            foreach (var resource in selection.Resources)
            {
                RequireLive();
                var source = ReadResource(resource, binding, script); configurations.Add(source);
                var entry = source.Tree.Entries.SingleOrDefault(item => item.RelativePath == resource.RelativePath && item.Kind == FileObjectKind.File)
                    ?? throw Invalid();
                total = checked(total + entry.SizeBytes);
                if (entry.SizeBytes > 1048576 || total > 1048576) throw new IOException("adapter_resource_input_limit");
                using var input = _draft?.Batch is not null
                    ? blobs.OpenVerified(new($"blobs/content/{entry.Sha256}.bin", entry.SizeBytes, entry.Sha256!))
                    : revisions.OpenSavedFile(source, entry);
                var bytes = new byte[checked((int)entry.SizeBytes)]; input.ReadExactly(bytes);
                var declaration = script.AdapterResources.Single(item => item.ResourceId == resource.ResourceId);
                var target = script.ConfigurationPaths[declaration.DeclarationIndex];
                inputs.Add(TaskResourceValue.Create(selection.OperationId, resource.ResourceId, source.Revision,
                    entry.Sha256!, bytes, declaration.Syntax) with { RelativePath = declaration.RelativePath,
                    SourcePath = target.RootId == script.RootId ? string.Join("/", new[] { target.RelativePath, declaration.RelativePath }
                        .Where(part => part.Length != 0)) : null });
                stamps.Add(new(resource.ResourceId, source.Revision, resource.RelativePath, entry.Sha256!));
            }
            Resources = inputs.ToImmutable(); Configurations = configurations.AsReadOnly();
            Stamp = new(binding.Id, binding.Revision, script.Revision, selection.ExtensionId,
                installedRevision, manifestDigest, stamps.ToImmutable());
            RequireCurrent();
        }
        catch { _rootOwnership.Dispose(); throw; }
    }

    internal void RequireCurrent()
    {
        RequireLive(); _source?.RequireCurrent();
        var (binding, script) = ReadDefinitions();
        if (script.Revision != Stamp.ScriptRevision) throw Invalid();
        if (IsSimulation)
        {
            if (SimulationInstallation(_lease, _database, _contracts, _roots, Selection.ExtensionId) !=
                (Stamp.InstalledRevision, Stamp.ManifestSha256)) throw Invalid();
        }
        else if (new ExtensionInstallations(_database, _contracts, _roots).ReadRuntime(Selection.ExtensionId)?.Metadata != _installed) throw Invalid();
        foreach (var selected in Selection.Resources)
        {
            var source = ReadResource(selected, binding, script);
            var expected = Stamp.Resources.Single(resource => resource.ResourceId == selected.ResourceId);
            var entry = source.Tree.Entries.SingleOrDefault(item => item.RelativePath == selected.RelativePath && item.Kind == FileObjectKind.File);
            if (entry?.Sha256 != expected.Sha256 || source.Revision != expected.Revision) throw Invalid();
        }
    }

    internal static (long Revision, string ManifestSha256) SimulationInstallation(InstanceLease lease, NexusStateDatabase database,
        ContractReader contracts, PayloadApplyRoots roots, string extensionId)
    {
        if (lease.DebugExtensions?.ReadAdapterInstallation(extensionId) is { } fixture) return fixture;
        if (new ExtensionInstallations(database, contracts, roots).ReadRuntimeMetadata(extensionId) is { } stored)
            return (stored.Revision, stored.Package.ManifestSha256);
        throw Invalid();
    }

    internal Func<string, string>? ReadSources(TaskAdapterExecutor executor, CancellationToken cancellation)
    {
        if (!executor.ReadsSources) return null;
        _source ??= new(_instance, _database, _lease, _manager, Selection.BindingId, Selection.ExpectedBindingRevision,
            Selection.ExtensionId, RequireLive, Root, _draft?.Owner);
        return relative =>
        {
            if (!executor.AllowsSource(relative)) throw new UnauthorizedAccessException("adapter_source_outside_declaration");
            var file = _source.ReadMetadata(relative, cancellation);
            return file is null ? "null" : StrictJson.ReadSource(file.Content);
        };
    }

    internal IReadOnlyList<ExecutionAdapterSourceFile>? FreezeSources(CancellationToken cancellation)
    {
        if (_source is null) return null;
        var frozen = _source.Freeze(cancellation);
        return frozen.Files.Select(file =>
        {
            var path = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(_source.Root.Path, file.Path.Replace('/', Path.DirectorySeparatorChar)));
            return new ExecutionAdapterSourceFile
            {
                RelativePath = file.Path, Path = path, Identity = FileTreeProtocol.ToWire(file.Identity),
                ParentIdentity = FileTreeProtocol.ToWire(PhysicalObjectIdentity.Read(Path.GetDirectoryName(path)!)),
                Content = new() { RelativePath = file.Content.RelativePath, SizeBytes = file.Content.SizeBytes, Sha256 = file.Content.Sha256 }
            };
        }).ToArray();
    }

    internal void RequireLive()
    {
        ObjectDisposedException.ThrowIf(_disposed, this); _lease.VerifyHeld(_instance); _requireCaller();
        if (!Root.IsActive) throw Invalid();
    }
    internal void BindCompilation(string fingerprint)
    { RequireLive(); if (!FileTreePolicy.Digest(fingerprint)) throw Invalid(); Stamp = Stamp with { CompilationFingerprint = fingerprint }; }

    private (AutomationBinding Binding, AutomationScript Script) ReadDefinitions()
    {
        var catalog = new AutomationDefinitionStore(_database).Read();
        var binding = _draft is { } draft ? DraftBindingOwner.Resolve(catalog, Selection.BindingId, draft.Owner) :
            catalog.Bindings.SingleOrDefault(item => item.Id == Selection.BindingId) ?? throw Invalid();
        var script = catalog.Scripts.SingleOrDefault(item => item.Id == binding.ScriptId) ?? throw Invalid();
        if (binding.Revision != Selection.ExpectedBindingRevision || script.Kind != AutomationKind.Specialized ||
            script.ExtensionId != Selection.ExtensionId || !IsDraft && !catalog.Users.Any(user => user.Id == binding.UserId)) throw Invalid();
        if (_draft?.Batch is { } batch)
        {
            var source = batch.Changes.Single(change => change.Address.ResourceId == BindingConfigurationSource.ResourceId);
            binding = BindingConfigurationSource.Apply(new(_instance, _contracts), binding, script, source.Tree);
        }
        return (binding, BindingScriptSource.Resolve(script, binding));
    }

    private ConfigurationRevision ReadResource(AdapterResourceSelection resource, AutomationBinding binding, AutomationScript script)
    {
        var declaration = script.AdapterResources.SingleOrDefault(item => item.ResourceId == resource.ResourceId && item.RelativePath == resource.RelativePath) ?? throw Invalid();
        var source = _draft?.Batch is { } batch ? ConfigurationRevisionPolicy.Next(null,
            batch.Changes.Single(item => item.Address == new ConfigurationAddress(binding.Id, declaration.ResourceId)), binding.UserId, script.Id) :
            AdapterConfigurationPolicy.RequireSaved(binding, script, declaration, new(_instance, _database, _contracts));
        ConfigurationRevisionPolicy.RequireCurrentContract(source, AdapterConfigurationPolicy.Contract(script, declaration));
        if (source.Revision != resource.ExpectedRevision || source.ScriptId != script.Id || source.UserId != binding.UserId) throw Invalid();
        return source;
    }

    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        try { _source?.Dispose(); }
        finally { _rootOwnership.Dispose(); }
    }

    private static IOException Invalid() => new("adapter_selected_source_changed");
}
