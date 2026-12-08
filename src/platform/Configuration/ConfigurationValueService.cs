using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

public sealed record ValuePreview(Guid OperationId, int SizeBytes, bool HasChanges);
public sealed record GenericConfigurationFile(int Position, string RelativePath, long SizeBytes, string Sha256);
public sealed record GenericConfigurationFiles(IReadOnlyList<GenericConfigurationFile> Items, int? NextPosition);
public sealed record GenericConfigurationResource(string ResourceId, long BindingRevision, long Revision,
    bool IsSaved, FileObjectKind Shape, int FileCount);
public sealed record GenericConfigurationDocument(long Revision, string SourceSha256, JsonElement Value);

public sealed record ConfigurationResourceView(string ResourceId, int DeclarationIndex, string Label, long Revision,
    bool IsSaved, FileObjectKind Shape, int FileCount, string RelativePath, ConfigurationSyntax? Syntax);
public sealed record ConfigurationOverview(Guid BindingId, long BindingRevision, Guid ScriptId, long ScriptRevision,
    AutomationKind Kind, string? ExtensionId, IReadOnlyList<ConfigurationResourceView> Resources);

public sealed class ConfigurationValueService
{
    private readonly RuntimeInstance _instance;
    private readonly InstanceLease _lease;
    private readonly AutomationDefinitionStore _definitions;
    private readonly ProfileSnapshotService.Revisions _revisions;
    private readonly ExecutionProviderRegistry? _providers;
    private readonly ResourceLeaseManager _resources;

    internal ConfigurationValueService(NexusStateDatabase database, ProfileSnapshotService.Revisions revisions,
        InstanceLease lease, ResourceLeaseManager resources, ExecutionProviderRegistry? providers = null)
    {
        _instance = database.Instance;
        lease.VerifyHeld(_instance);
        _lease = lease; _resources = resources; _definitions = new(database);
        _revisions = revisions; _providers = providers;
    }

    public IReadOnlyList<GenericConfigurationResource> Read(Guid bindingId)
    {
        var (binding, script) = Definitions(bindingId);
        return Array.AsReadOnly(script.ConfigurationPaths.Select(path =>
        {
            var id = GenericConfigurationPolicy.ResourceId(path);
            var stored = _revisions.ReadStored(new(bindingId, id));
            var saved = stored is null ? null : GenericConfigurationPolicy.RequireStored(binding, script, path, stored);
            return new GenericConfigurationResource(id, binding.Revision, saved?.Revision ?? 0,
                saved is not null, saved?.Tree.Shape ?? FileObjectKind.Missing,
                saved?.Tree.Entries.Count(item => item.Kind == FileObjectKind.File) ?? 0);
        }).ToArray());
    }

    public GenericConfigurationFiles ReadFiles(Guid bindingId, string resourceId, long revision, int afterPosition, int limit)
    {
        if (afterPosition is < -1 or > 4095 || limit is < 1 or > 100) throw new ConfigurationException("configuration_value_query_invalid");
        var saved = RequireSaved(new(bindingId, resourceId), null);
        if (saved.Revision != revision) throw new ConfigurationException("configuration_revision_conflict");
        var items = saved.Tree.Entries.Select((item, position) => (Item: item, Position: position))
            .Where(value => value.Position > afterPosition && value.Item.Kind == FileObjectKind.File).Take(limit + 1)
            .Select(value => new GenericConfigurationFile(value.Position, value.Item.RelativePath, value.Item.SizeBytes, value.Item.Sha256!)).ToArray();
        var page = items.Take(limit).ToArray();
        return new(Array.AsReadOnly(page), items.Length > limit ? page[^1].Position : null);
    }

    public Stream OpenOriginal(Guid bindingId, string resourceId, long revision, string relativePath, string sourceSha256)
    {
        var saved = RequireSaved(new(bindingId, resourceId), null);
        if (saved.Revision != revision) throw new ConfigurationException("configuration_revision_conflict");
        var entry = saved.Tree.Entries.SingleOrDefault(item => item.RelativePath == relativePath && item.Kind == FileObjectKind.File)
            ?? throw new ConfigurationException("configuration_resource_missing");
        if (entry.Sha256 != sourceSha256) throw new ConfigurationException("configuration_source_changed");
        return _revisions.OpenCurrentFile(saved, entry);
    }

    public GenericConfigurationDocument ReadDocument(Guid bindingId, string resourceId, long revision,
        string relativePath, string sourceSha256, ConfigurationSyntax syntax)
    {
        if (!Enum.IsDefined(syntax) || syntax == ConfigurationSyntax.Opaque)
            throw new ConfigurationException("configuration_resource_opaque");
        using var input = OpenOriginal(bindingId, resourceId, revision, relativePath, sourceSha256);
        if (input.Length > StrictJson.MaximumBytes) throw new ConfigurationException("configuration_document_limit");
        var bytes = new byte[checked((int)input.Length)];
        try
        {
            input.ReadExactly(bytes);
            var root = new ConfigurationSelector([]);
            using var document = new ConfigurationDocument(new(Guid.NewGuid(), resourceId, revision, sourceSha256),
                syntax, new([new(root, true)], [], []), bytes);
            return new(revision, sourceSha256, document.Read(root));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal ValuePreview Preview(string subject, Guid bindingId, long bindingRevision, string relativePath, ConfigurationSyntax syntax,
        ConfigurationPatchRequest request)
    {
        RequireValueRequest(relativePath, syntax);
        var (address, _, access) = DecodeTarget(bindingId, request);
        var saved = RequireSaved(address, bindingRevision);
        using var preview = PreparePatch(saved, bindingRevision, subject, relativePath, syntax, access, request, null);
        return new(request.Binding.OperationId, preview.Bytes.Length, preview.HasChanges);
    }

    internal ConfigurationSaveResult Apply(string subject, Guid bindingId, long bindingRevision, string relativePath, ConfigurationSyntax syntax,
        ConfigurationPatchRequest request, DateTimeOffset now)
    {
        RequireValueRequest(relativePath, syntax);
        var (address, contract, access) = DecodeTarget(bindingId, request);
        var digest = Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(new
        {
            address, expectedBindingRevision = bindingRevision, contract, relativePath, syntax, access, request
        }, null)));
        var prior = _revisions.LookupSource(request.Binding.OperationId, subject, address, digest);
        if (prior is not null) return prior;
        var admission = _resources.TryAcquire(request.Binding.OperationId, ProfileSnapshotService.Revisions.Claims(address));
        using var root = admission.Lease ?? throw new ConfigurationException(admission.Denial == ResourceLeaseDenial.Conflict
            ? "configuration_resource_conflict" : "configuration_host_unavailable");
        prior = _revisions.LookupSource(request.Binding.OperationId, subject, address, digest);
        if (prior is not null) return prior;
        var saved = RequireSaved(address, bindingRevision);
        using var patch = PreparePatch(saved, bindingRevision, subject, relativePath, syntax, access, request, digest);
        return _revisions.CommitPatch(patch, now, default);
    }

    private DocumentPatch PreparePatch(ConfigurationRevision saved, long bindingRevision, string subject, string path,
        ConfigurationSyntax syntax, ConfigurationDocumentAccess access, ConfigurationPatchRequest request, string? digest)
    {
        var entry = saved.Tree.Entries.SingleOrDefault(item => item.RelativePath == path && item.Kind == FileObjectKind.File)
            ?? throw new ConfigurationException("configuration_resource_missing");
        using var input = _revisions.OpenCurrentFile(saved, entry);
        return ConfigurationDocument.PreparePatch(input, saved, entry, bindingRevision, subject, syntax, access, request, digest);
    }

    private void RequireValueRequest(string relativePath, ConfigurationSyntax syntax)
    {
        _lease.VerifyHeld(_instance);
        if (!Enum.IsDefined(syntax) || syntax == ConfigurationSyntax.Opaque ||
            relativePath.Length > 1024) throw new ConfigurationException("configuration_generic_value_request_invalid");
        if (relativePath.Length != 0) PhysicalPathPolicy.ValidateRelativePath(relativePath);
    }

    private static (ConfigurationAddress Address, ConfigurationContractStamp Contract, ConfigurationDocumentAccess Access)
        DecodeTarget(Guid bindingId, ConfigurationPatchRequest request)
    {
        var id = request.Binding.ResourceId;
        if (!id.StartsWith("generic-", StringComparison.Ordinal) || !FileTreePolicy.Digest(id["generic-".Length..]))
            throw new ConfigurationException("configuration_generic_definition_unbound");
        var grants = request.Edits.Select(edit => new ConfigurationAccessGrant(edit.Selector, false)).ToImmutableArray();
        // The inverse stamp is used only for exact original-operation lookup; new effects still require the actual saved declaration.
        return (new(bindingId, id), new(1, id["generic-".Length..], null, false), ConfigurationPatchPolicy.Freeze(new ConfigurationDocumentAccess(grants, grants, [])));
    }

    private ConfigurationRevision RequireSaved(ConfigurationAddress address, long? bindingRevision)
    {
        var (binding, script) = Definitions(address.BindingId);
        if (bindingRevision is { } expected && binding.Revision != expected)
            throw new ConfigurationException("configuration_binding_revision_conflict");
        var path = script.ConfigurationPaths.SingleOrDefault(item => GenericConfigurationPolicy.ResourceId(item) == address.ResourceId)
            ?? throw new ConfigurationException("configuration_generic_definition_unbound");
        return GenericConfigurationPolicy.RequireSaved(binding, script, path, _revisions);
    }

    [SupportedOSPlatform("windows")]
    public ConfigurationOverview ReadOverview(Guid bindingId) => _lease.PublishExecution(() =>
    {
        var (binding, script) = ReadDefinitions(bindingId);
        var resources = new List<ConfigurationResourceView>();
        using var provider = ProviderConfigurationPolicy.Acquire(script, _providers);
        if (script.Kind == AutomationKind.Generic)
        {
            foreach (var (path, index) in script.ConfigurationPaths.Select((path, index) => (path, index)))
            {
                var id = GenericConfigurationPolicy.ResourceId(path);
                var stored = _revisions.ReadStored(new(binding.Id, id));
                var saved = stored is null ? null : GenericConfigurationPolicy.RequireStored(binding, script, path, stored);
                resources.Add(View(id, index, path.RelativePath, "", null, saved));
            }
        }
        else if (provider is not null)
        {
            foreach (var declaration in ProviderConfigurationPolicy.Declarations(script, provider))
            {
                var stored = _revisions.ReadStored(new(binding.Id, declaration.ResourceId));
                var saved = stored is null ? null : ProviderConfigurationPolicy.RequireStored(binding, script, declaration, provider, stored);
                resources.Add(View(declaration.ResourceId, declaration.DeclarationIndex,
                    script.ConfigurationPaths[declaration.DeclarationIndex].RelativePath, "", null, saved));
            }
        }
        else foreach (var resource in script.AdapterResources)
        {
            var stored = _revisions.ReadStored(new(binding.Id, resource.ResourceId));
            var saved = stored is null ? null : AdapterConfigurationPolicy.RequireStored(binding, script, resource, stored);
            resources.Add(View(resource.ResourceId, resource.DeclarationIndex,
                script.ConfigurationPaths[resource.DeclarationIndex].RelativePath, resource.RelativePath, resource.Syntax, saved));
        }
        var result = new ConfigurationOverview(binding.Id, binding.Revision, script.Id, script.Revision, script.Kind, script.ExtensionId, resources.AsReadOnly());
        return provider is null ? result : provider.Use(_ => result);
    });

    private static ConfigurationResourceView View(string id, int index, string label, string relative,
        ConfigurationSyntax? syntax, ConfigurationRevision? saved) => new(id, index, label, saved?.Revision ?? 0,
            saved is not null, saved?.Tree.Shape ?? FileObjectKind.Missing,
            saved?.Tree.Entries.Count(item => item.Kind == FileObjectKind.File) ?? 0, relative, syntax);

    private (AutomationBinding Binding, AutomationScript Script) Definitions(Guid bindingId)
    {
        var (binding, script) = ReadDefinitions(bindingId);
        if (script.Kind != AutomationKind.Generic) throw new ConfigurationException("configuration_generic_definition_unbound");
        return (binding, script);
    }

    private (AutomationBinding Binding, AutomationScript Script) ReadDefinitions(Guid bindingId)
    {
        _lease.VerifyHeld(_instance);
        var catalog = _definitions.Read();
        var binding = catalog.Bindings.SingleOrDefault(item => item.Id == bindingId)
            ?? throw new ConfigurationException("configuration_binding_missing");
        var script = Core.Automation.BindingScriptSource.Resolve(catalog.Scripts.Single(item => item.Id == binding.ScriptId), binding);
        return (binding, script);
    }
}
