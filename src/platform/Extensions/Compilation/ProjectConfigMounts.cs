using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Extensibility.Compilation;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

internal sealed record ProjectConfigMount(string Path, ConfigurationRevision Saved, BlobReference Manifest);
internal sealed record CapturedConfigFile(string Path, ConfigurationReadStamp Source, BlobReference Content);

[SupportedOSPlatform("windows")]
internal sealed class ProjectConfigMounts : IDisposable
{
    private readonly SelectedProjectSource _source;
    private readonly InstanceLease _lease;
    private readonly RuntimeInstance _instance;
    private readonly ProfileSnapshotService.Revisions _revisions;
    private readonly RuntimePayloadStore _blobs;
    private readonly ProjectReadLease _resources;
    private readonly List<IDisposable> _held = [];
    private readonly Dictionary<string, (CapturedConfigFile File, byte[] Bytes)> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly ImmutableArray<ConfigurationReadStamp> _markers;
    private long _bytes;
    private bool _disposed;
    internal ImmutableArray<ProjectConfigMount> Mounts { get; }
    internal IReadOnlyList<SourceConfiguration> Metadata
    {
        get
        {
            Check();
            return Array.AsReadOnly(Mounts.Select(item => new SourceConfiguration(item.Saved.Address.ResourceId, item.Path,
                item.Saved.Revision, item.Saved.Contract.Revision, item.Saved.Contract.DefinitionSha256, item.Manifest.Sha256,
                item.Saved.Tree.Shape == FileObjectKind.File ? SourceEntryKind.File : SourceEntryKind.Directory,
                item.Saved.Contract.RequiresInstance, item.Saved.Contract.InstanceKey)).ToArray());
        }
    }
    internal ImmutableArray<ConfigurationReadStamp> ReadSet => ConfigurationReadPolicy.Freeze(_markers.Concat(_files.Values.Select(item => item.File.Source))
        .DistinctBy(item => (item.Address, item.RelativePath)).ToArray());

    internal ProjectConfigMounts(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease, ResourceLeaseManager resources,
        SelectedProjectSource source, ResourceOperationLease? actualRoot, ConfigurationRevisionBatch? staged,
        CancellationToken cancellation)
    {
        source.RequireOwner(instance, database, lease, resources);
        _source = source; _lease = lease; _instance = instance; _blobs = new(instance, new()); _revisions = new(instance, database, new());
        var binding = source.Binding; var script = source.Script; var mounts = ImmutableArray.CreateBuilder<ProjectConfigMount>();
        var markers = ImmutableArray.CreateBuilder<ConfigurationReadStamp>();
        foreach (var declaration in script.AdapterResources.OrderBy(item => item.DeclarationIndex))
        {
            var target = script.ConfigurationPaths[declaration.DeclarationIndex];
            if (target.RootId != script.RootId) throw new IOException("project_configuration_root_unbound");
            PhysicalPathPolicy.ValidateRelativePath(target.RelativePath);
            var mount = ReadMount(target.RelativePath, declaration, staged, cancellation);
            var saved = mount.Saved;
            var entry = saved.Tree.Entries.Single(item => item.RelativePath == declaration.RelativePath && item.Kind == FileObjectKind.File);
            mounts.Add(mount);
            markers.Add(new(saved.Address, saved.Revision, binding.Revision, saved.Contract, entry.RelativePath, entry.Sha256!));
        }
        Mounts = mounts.ToImmutable(); _markers = ConfigurationReadPolicy.Freeze(markers);
        if (Mounts.Any(left => Mounts.Any(right => !ReferenceEquals(left, right) &&
            (left.Path.Equals(right.Path, StringComparison.OrdinalIgnoreCase) || left.Path.StartsWith(right.Path + "/", StringComparison.OrdinalIgnoreCase)))))
            throw new IOException("project_configuration_mount_overlap");
        var claims = _markers.Select(item => new ResourceClaim(ProfileSnapshotService.Revisions.ResourceKey(item.Address), ResourceClaimMode.Reference))
            .Append(new("runtime:payloads", ResourceClaimMode.Reference)).Append(new("automation:definitions", ResourceClaimMode.Reference));
        _resources = ProjectReadLease.Acquire(resources, claims, actualRoot);
        try
        {
            if (source.Draft is null)
            {
                long bytes = 0;
                foreach (var mount in Mounts)
                {
                    var entry = new ConfigurationReadFiles(mount.Saved).Require(_markers.Single(item => item.Address == mount.Saved.Address));
                    if ((bytes += entry.SizeBytes) > 32 * 1024 * 1024) throw new ConfigurationException("configuration_read_set_limit");
                    _held.Add(_revisions.OpenSavedFile(mount.Saved, entry));
                }
            }
            foreach (var mount in Mounts) _held.Add(_blobs.OpenVerified(mount.Manifest));
            RequireCurrent();
        }
        catch { Dispose(); throw; }
    }

    private ProjectConfigMount ReadMount(string path, AutomationAdapterResource declaration, ConfigurationRevisionBatch? staged,
        CancellationToken cancellation)
    {
        var binding = _source.Binding; var script = _source.Script;
        if (_source.Draft is null)
        {
            var saved = AdapterConfigurationPolicy.RequireSaved(binding, script, declaration, _revisions);
            var stored = _revisions.ReadStored(saved.Address) ?? throw new IOException("project_configuration_unavailable");
            if (stored.Revision.Revision != saved.Revision || stored.Revision.Contract != saved.Contract) throw new IOException("project_configuration_changed");
            return new(path, saved with { Tree = FileTreePolicy.Freeze(saved.Tree) }, stored.Manifest);
        }
        var address = new ConfigurationAddress(binding.Id, declaration.ResourceId);
        var contract = AdapterConfigurationPolicy.Contract(script, declaration);
        var change = staged?.Changes.SingleOrDefault(item => item.Address == address);
        if (staged is not null && (change is null || change.Contract != contract))
            throw new IOException("project_configuration_changed");
        var tree = change?.Tree ?? _source.CaptureResource(path, cancellation).Archive.Snapshot;
        var revision = new ConfigurationRevision(address, 1, binding.UserId, binding.ScriptId, contract, FileTreePolicy.Freeze(tree));
        return new(path, revision, ProfileSnapshotService.WriteSnapshot(_blobs, revision.Tree));
    }

    internal bool TryRead(string relative, out SourceFile? file, CancellationToken cancellation)
    {
        Check(); cancellation.ThrowIfCancellationRequested(); PhysicalPathPolicy.ValidateRelativePath(relative); file = null;
        var mount = ProjectConfigDirectories.Match(Mounts, relative);
        if (mount is null)
        {
            if (Mounts.Any(item => item.Path.StartsWith(relative + "/", StringComparison.OrdinalIgnoreCase)))
                throw new IOException("project_configuration_shape_invalid");
            return false;
        }
        if (_files.TryGetValue(relative, out var previous))
        {
            if (previous.File.Path != relative) throw new IOException("project_configuration_alias_changed");
            file = Value(previous.File, previous.Bytes); return true;
        }
        var path = relative == mount.Path ? "" : relative[(mount.Path.Length + 1)..];
        var entry = mount.Saved.Tree.Entries.SingleOrDefault(item => item.RelativePath.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return true;
        if (entry.RelativePath != path || entry.Kind != FileObjectKind.File) throw new IOException("project_configuration_shape_invalid");
        if (_files.Count >= 128 || entry.SizeBytes is < 1 or > 8 * 1024 * 1024 || _bytes + entry.SizeBytes > 32 * 1024 * 1024)
            throw new IOException("project_configuration_source_limit");
        var reference = new BlobReference($"blobs/content/{entry.Sha256}.bin", entry.SizeBytes, entry.Sha256!);
        var input = _source.Draft is null ? _revisions.OpenSavedFile(mount.Saved, entry) : _blobs.OpenVerified(reference);
        try
        {
            var bytes = new byte[checked((int)entry.SizeBytes)]; input.ReadExactly(bytes); cancellation.ThrowIfCancellationRequested();
            var stamp = new ConfigurationReadStamp(mount.Saved.Address, mount.Saved.Revision, _source.Binding.Revision,
                mount.Saved.Contract, path, entry.Sha256!);
            var captured = new CapturedConfigFile(relative, stamp, reference);
            _source.ReserveInput(relative, bytes.Length);
            _files.Add(relative, (captured, bytes)); _bytes += bytes.LongLength; _held.Add(input); file = Value(captured, bytes); return true;
        }
        catch { input.Dispose(); throw; }
    }

    internal ImmutableArray<CapturedConfigFile> Capture()
    { RequireCurrent(); return _files.Values.Select(item => item.File).OrderBy(item => item.Path, StringComparer.Ordinal).ToImmutableArray(); }

    internal BlobReference[] FreezeContents(CancellationToken cancellation)
    {
        RequireCurrent();
        if (_source.Draft is null)
            foreach (var mount in Mounts) _revisions.FreezeProfileContent(mount.Saved, cancellation);
        return Mounts.SelectMany(item => item.Saved.Tree.Entries).Where(entry => entry.Kind == FileObjectKind.File)
            .Select(entry => BlobReference.Content(entry.Sha256!, entry.SizeBytes)).ToArray();
    }

    internal bool TryList(string relative, out SourceDirectory? directory)
    {
        Check(); if (relative.Length != 0) PhysicalPathPolicy.ValidateRelativePath(relative);
        return ProjectConfigDirectories.TryList(Mounts, relative, out directory);
    }
    internal SourceDirectory MergeDirectory(string relative, SourceDirectory original)
    { Check(); return ProjectConfigDirectories.Merge(Mounts, relative, original); }

    internal void RequireCurrent()
    {
        Check(); _source.RequireCurrent();
        if (_source.Draft is not null) return;
        foreach (var mount in Mounts)
        {
            if (_revisions.ReadCurrentRevision(mount.Saved.Address) == mount.Saved.Revision) continue;
            var current = _revisions.Read(mount.Saved.Address);
            if (current?.Revision != mount.Saved.Revision || current.Contract != mount.Saved.Contract || current.UserId != mount.Saved.UserId ||
                current.ScriptId != mount.Saved.ScriptId || current.Tree.Shape != mount.Saved.Tree.Shape ||
                !current.Tree.Entries.SequenceEqual(mount.Saved.Tree.Entries)) throw new IOException("project_configuration_changed");
        }
    }

    private SourceFile Value(CapturedConfigFile file, byte[] bytes) =>
        new(file.Path, file.Content.Sha256, ProjectConfigDirectories.Identity(Mounts.Single(item => item.Saved.Address == file.Source.Address),
            file.Source.RelativePath), bytes.ToArray());
    private void Check()
    {
        ObjectDisposedException.ThrowIf(_disposed, this); _lease.VerifyHeld(_instance); _source.RequireLive();
        if (!_resources.IsActive) throw new IOException("project_configuration_unavailable");
    }
    internal void RequireLive() => Check();
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        for (var index = _held.Count - 1; index >= 0; index--) _held[index].Dispose();
        _resources.Dispose();
    }
}

internal static class ProjectConfigDirectories
{
    internal static bool TryList(IReadOnlyList<ProjectConfigMount> mounts, string relative, out SourceDirectory? directory)
    {
        directory = null;
        var mount = Match(mounts, relative);
        if (mount is null) return false;
        var path = relative == mount.Path ? "" : relative[(mount.Path.Length + 1)..];
        var node = mount.Saved.Tree.Entries.SingleOrDefault(item => item.RelativePath.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (node is null) { directory = new(false, []); return true; }
        if (node.RelativePath != path || node.Kind != FileObjectKind.Directory) throw new IOException("project_configuration_shape_invalid");
        var entries = mount.Saved.Tree.Entries.Where(item => item.RelativePath != path && Parent(item.RelativePath) == path)
            .Select(item => new SourceEntry(Name(item.RelativePath), item.Kind == FileObjectKind.File ? SourceEntryKind.File : SourceEntryKind.Directory,
                Identity(mount, item.RelativePath))).OrderBy(item => item.Name, StringComparer.Ordinal).ToArray();
        directory = new(true, Array.AsReadOnly(entries)); return true;
    }

    internal static SourceDirectory Merge(IReadOnlyList<ProjectConfigMount> mounts, string relative, SourceDirectory original)
    {
        var entries = original.Entries.ToDictionary(item => item.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var mount in mounts)
        {
            var prefix = relative.Length == 0 ? "" : relative + "/";
            if (!mount.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (!mount.Path.StartsWith(prefix, StringComparison.Ordinal)) throw new IOException("project_configuration_alias_changed");
            var suffix = mount.Path[prefix.Length..]; var split = suffix.IndexOf('/'); var name = split < 0 ? suffix : suffix[..split];
            var kind = split < 0 && mount.Saved.Tree.Shape == FileObjectKind.File ? SourceEntryKind.File : SourceEntryKind.Directory;
            entries[name] = new(name, kind, Identity(mount, split < 0 ? "" : suffix[..split]));
        }
        return new(original.Exists || entries.Count > 0,
            Array.AsReadOnly(entries.Values.OrderBy(item => item.Name, StringComparer.Ordinal).ToArray()));
    }

    internal static ProjectConfigMount? Match(IReadOnlyList<ProjectConfigMount> mounts, string relative)
    {
        var mount = mounts.SingleOrDefault(item => relative.Equals(item.Path, StringComparison.OrdinalIgnoreCase) ||
            relative.StartsWith(item.Path + "/", StringComparison.OrdinalIgnoreCase));
        if (mount is not null && !relative.Equals(mount.Path, StringComparison.Ordinal) && !relative.StartsWith(mount.Path + "/", StringComparison.Ordinal))
            throw new IOException("project_configuration_alias_changed");
        return mount;
    }

    internal static string Identity(ProjectConfigMount mount, string relative) => "configuration:" + mount.Saved.Address.BindingId.ToString("D") +
        "/" + mount.Saved.Address.ResourceId + "/" + mount.Saved.Revision + "/" + mount.Manifest.Sha256 + "/" +
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(relative)));
    private static string Parent(string path) => path.LastIndexOf('/') is var split && split >= 0 ? path[..split] : "";
    private static string Name(string path) => path[(path.LastIndexOf('/') + 1)..];
}

internal sealed record ProjectInputIntent(string Key, long ExpectedRevision, SecretDisposition Disposition);
internal sealed record ProjectProtectedEdit(ProjectInputIntent Intent, SecretValue? Value);

internal sealed class ProjectProtectedEdits : IDisposable
{
    internal IReadOnlyList<ProjectProtectedEdit> Values { get; }
    internal ProjectInputIntent[] Intents => Values.Select(value => value.Intent).ToArray();

    private ProjectProtectedEdits(IReadOnlyList<ProjectProtectedEdit> values) => Values = values;

    internal static ProjectProtectedEdits Read(JsonElement body, bool material)
    {
        var values = new List<ProjectProtectedEdit>();
        try
        {
            if (body.TryGetProperty("protectedInputs", out var inputs))
            {
                if (inputs.ValueKind != JsonValueKind.Array || inputs.GetArrayLength() > 32) throw Invalid();
                foreach (var input in inputs.EnumerateArray())
                {
                    if (input.ValueKind != JsonValueKind.Object || input.EnumerateObject().Any(pair =>
                        pair.Name is not ("key" or "expectedRevision" or "intent" or "value"))) throw Invalid();
                    var key = input.GetProperty("key").GetString() ?? throw Invalid();
                    if (key is not { Length: > 0 and <= 80 } || key.Any(value => value is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')) ||
                        !input.GetProperty("expectedRevision").TryGetInt64(out var revision) || revision is < 0 or >= SecretFieldReference.MaximumRevision) throw Invalid();
                    var intent = input.GetProperty("intent").GetString() switch
                    { "keep" => SecretDisposition.Keep, "set" => SecretDisposition.Set, "clear" => SecretDisposition.Clear, _ => throw Invalid() };
                    var hasValue = input.TryGetProperty("value", out var value);
                    if (hasValue != (material && intent == SecretDisposition.Set)) throw Invalid();
                    if (!hasValue)
                    {
                        values.Add(new(new(key, revision, intent), null));
                        continue;
                    }
                    var text = value.GetString() ?? throw Invalid();
                    if (text.Length is < 1 or > 4096) throw Invalid();
                    values.Add(new(new(key, revision, intent), new SecretValue(text.AsSpan())));
                }
                if (values.Select(value => value.Intent.Key).Distinct(StringComparer.Ordinal).Count() != values.Count) throw Invalid();
            }
            return new(values);
        }
        catch { foreach (var value in values) value.Value?.Dispose(); throw; }
    }

    public void Dispose() { foreach (var value in Values) value.Value?.Dispose(); }
    private static IOException Invalid() => new("project_protected_input_invalid");
}
