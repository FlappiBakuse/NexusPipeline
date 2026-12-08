using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Compilation;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

internal sealed record ProjectPreviewAsset(string Name, string Kind, long SizeBytes, string Sha256);
internal sealed record ProjectPreview(Guid PreviewId, string Fingerprint, bool CanExecute, string RootIndex,
    DateTimeOffset ExpiresAt, IReadOnlyList<ProjectPreviewAsset> Assets);
internal sealed record ProjectPreviewRead(string Name, string Sha256, string ContentBase64);

[SupportedOSPlatform("windows")]
internal sealed class ProjectPreviewService : IAsyncDisposable
{
    internal const long MaximumBytes = 32 * 1024 * 1024;
    private readonly object _gate = new();
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly InstanceLease _lease;
    private readonly ContractReader _contracts;
    private readonly ExtensionInstallations _installed;
    private readonly ExtensionActivator _activator;
    private readonly TimeProvider _clock;
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ChangeSignal _changed = new();
    private readonly Task _sweep;
    private bool _disposed;
    private long _bytes;
    private sealed record Entry(Guid Id, string Subject, ProjectPreviewSource Source, DateTimeOffset Expires,
        CancellationToken OwnerLifetime, CancellationTokenRegistration Registration);

    internal ProjectPreviewService(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease, ResourceLeaseManager resources,
        ContractReader contracts, PayloadApplyRoots roots, ExtensionActivator activator, TimeProvider? clock)
    {
        lease.VerifyHeld(instance); lease.RequireExtensionActivator(activator, resources);
        _instance = instance; _database = database; _lease = lease; _contracts = contracts;
        _installed = new(database, contracts, roots); _activator = activator; _clock = clock ?? TimeProvider.System;
        _sweep = SweepAsync();
    }

    internal ValueTask<ProjectPreview> PrepareAsync(ProjectCompilationService compilation, string subject, Guid bindingId, long bindingRevision,
        string extensionId, Action requireCaller, CancellationToken cancellation, CancellationToken ownerLifetime,
        JsonElement? selection, ProjectBindingDraft? draft)
    {
        RequireSubject(subject); requireCaller();
        return compilation.PreviewAsync(bindingId, bindingRevision, extensionId, selection, requireCaller,
            (source, current) => ValueTask.FromResult(Publish(subject, source, current, ownerLifetime)), cancellation, draft);
    }

    internal ValueTask<ProjectPreview> PrepareScriptAsync(ScriptProjectService compilation, string subject, Guid scriptId,
        long scriptRevision, string extensionId, JsonElement selection, Action requireCaller, CancellationToken cancellation,
        CancellationToken ownerLifetime)
    {
        RequireSubject(subject); requireCaller();
        return compilation.PreviewAsync(scriptId, scriptRevision, extensionId, selection, requireCaller,
            (source, graph, consumer, provider, current) => ValueTask.FromResult(Publish(subject,
                ProjectPreviewSource.Script(source, graph, consumer, provider, selection, cancellation),
                current, ownerLifetime)), cancellation);
    }

    private ProjectPreview Publish(string subject, ProjectPreviewSource source, Action current, CancellationToken ownerLifetime)
    {
        current();
        var previewIndex = source.PreviewIndex ?? throw new IOException("project_preview_undeclared");
        ownerLifetime.ThrowIfCancellationRequested();
        var id = Guid.NewGuid();
        var entry = new Entry(id, subject, source, _clock.GetUtcNow().AddMinutes(2), ownerLifetime,
            ownerLifetime.Register(_changed.Pulse));
        try
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this); Expire();
                foreach (var old in _entries.Values.Where(item => item.Subject == subject && item.Source.OwnerId == source.OwnerId && item.Source.IsScript == source.IsScript).ToArray())
                    Remove(old);
                if (_entries.Count >= 8 || source.SizeBytes > MaximumBytes - _bytes) throw new IOException("project_preview_capacity");
                _entries.Add(id, entry); _bytes += source.SizeBytes;
                _changed.Pulse();
            }
            current();
            return new ProjectPreview(id, source.Fingerprint, source.CanExecute, previewIndex,
                entry.Expires, Array.AsReadOnly(source.Assets.Where(item => source.Contents.ContainsKey(item.Name)).Select(item => new ProjectPreviewAsset(item.Name,
                    item.Kind.ToString().ToLowerInvariant(), item.Content.SizeBytes, item.Content.Sha256)).ToArray()));
        }
        catch { lock (_gate) Remove(entry); throw; }
    }

    internal ProjectPreviewRead Read(string subject, Guid previewId, string assetName, Action requireCaller)
    {
        RequireSubject(subject); requireCaller(); Entry entry;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this); Expire();
            entry = _entries.GetValueOrDefault(previewId) ?? throw Unavailable();
            if (entry.Subject != subject) throw new UnauthorizedAccessException("project_preview_subject_unbound");
        }
        Current(entry, requireCaller);
        if (!entry.Source.Contents.TryGetValue(assetName, out var bytes))
            throw new UnauthorizedAccessException("project_preview_asset_forbidden");
        var asset = entry.Source.Assets.Single(item => item.Name == assetName);
        var result = new ProjectPreviewRead(asset.Name, asset.Content.Sha256, Convert.ToBase64String(bytes));
        Current(entry, requireCaller);
        return result;
    }

    internal bool Release(string subject, Guid previewId)
    {
        RequireSubject(subject);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this); Expire();
            if (!_entries.TryGetValue(previewId, out var entry)) return false;
            if (entry.Subject != subject) throw new UnauthorizedAccessException("project_preview_subject_unbound");
            Remove(entry); return true;
        }
    }

    private void Current(Entry entry, Action requireCaller)
    {
        requireCaller(); _lease.VerifyHeld(_instance);
        lock (_gate)
            if (_disposed || entry.OwnerLifetime.IsCancellationRequested || entry.Expires <= _clock.GetUtcNow() ||
                !_entries.TryGetValue(entry.Id, out var active) || !ReferenceEquals(entry, active)) throw Unavailable();
        var value = entry.Source; var definitions = new AutomationDefinitionStore(_database).Read();
        var binding = value.Draft is not null ? DraftBindingOwner.Resolve(definitions, value.OwnerId, value.Draft) :
            value.IsScript ? null : definitions.Bindings.SingleOrDefault(item => item.Id == value.OwnerId);
        var script = definitions.Scripts.SingleOrDefault(item => item.Id == (value.IsScript ? value.OwnerId : binding?.ScriptId));
        var root = definitions.Roots.SingleOrDefault(item => item.Id == script?.RootId);
        if ((value.IsScript ? script?.Revision : binding?.Revision) != value.OwnerRevision || script?.Revision != value.ScriptRevision ||
            root?.Id != value.RootId || root.Revision != value.RootRevision || PhysicalObjectIdentity.Read(root.Path) != value.RootIdentity)
            throw Unavailable();
        if (_installed.ReadRuntime(value.Consumer.ExtensionId)?.Metadata != value.Consumer ||
            _installed.ReadRuntime(value.Provider.ExtensionId)?.Metadata != value.Provider) throw Unavailable();
        _ = _activator.RequirePublishedRuntime(value.Consumer.ExtensionId); _ = _activator.RequirePublishedRuntime(value.Provider.ExtensionId);
        if (value.Draft is not null) return;
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        new ProfileSnapshotService.Revisions(_instance, _database, _contracts).RequireReadSet(connection, transaction, value.ReadSet);
    }

    private async Task SweepAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                Task changed;
                DateTimeOffset? due;
                lock (_gate)
                {
                    Expire();
                    changed = _changed.Observe();
                    due = _entries.Values.Select(item => (DateTimeOffset?)item.Expires).Min();
                }
                await ChangeSignal.WaitAsync(changed, due, _clock, _lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
    }
    private void Expire()
    { foreach (var entry in _entries.Values.Where(item => item.Expires <= _clock.GetUtcNow() || item.OwnerLifetime.IsCancellationRequested).ToArray()) Remove(entry); }
    private void Remove(Entry entry)
    {
        if (_entries.Remove(entry.Id)) _bytes -= entry.Source.SizeBytes;
        entry.Registration.Dispose();
        _changed.Pulse();
    }
    private static void RequireSubject(string subject)
    {
        if (string.IsNullOrWhiteSpace(subject) || subject.Length > 256 || subject.Any(char.IsControl)) throw new ArgumentException("project_subject_invalid");
    }
    private static IOException Unavailable() => new("project_preview_unavailable");
    public async ValueTask DisposeAsync()
    {
        lock (_gate) { if (_disposed) return; _disposed = true; }
        await _lifetime.CancelAsync().ConfigureAwait(false); await _sweep.ConfigureAwait(false);
        lock (_gate) foreach (var entry in _entries.Values.ToArray()) Remove(entry);
        _lifetime.Dispose();
    }
}

internal sealed record ProjectPreviewSource(Guid OwnerId, bool IsScript, long OwnerRevision, long ScriptRevision,
    Guid RootId, long RootRevision, PhysicalObjectIdentity RootIdentity, ExtensionInstalledMetadata Consumer,
    ExtensionInstalledMetadata Provider, ImmutableArray<ConfigurationReadStamp> ReadSet,
    ImmutableArray<CompiledProjectAsset> Assets, string Fingerprint, bool CanExecute, string? PreviewIndex)
{
    internal DraftBindingIdentity? Draft { get; init; }
    internal ImmutableDictionary<string, byte[]> Contents { get; init; } = ImmutableDictionary<string, byte[]>.Empty;
    internal long SizeBytes => Contents.Values.Sum(item => item.LongLength);

    [SupportedOSPlatform("windows")]
    internal static ProjectPreviewSource Script(SelectedProjectSource source,
        FrozenCompilation graph, ProjectCompilerInstallation consumer, ProjectCompilerInstallation provider, JsonElement selection,
        CancellationToken cancellation)
    {
        if (!source.IsScriptAuthority) throw new IOException("project_script_authority_required");
        cancellation.ThrowIfCancellationRequested();
        return Create(source, graph, consumer, provider, selection, [], false);
    }

    [SupportedOSPlatform("windows")]
    internal static ProjectPreviewSource Create(SelectedProjectSource source, FrozenCompilation graph,
        ProjectCompilerInstallation consumer, ProjectCompilerInstallation provider, JsonElement selection,
        ImmutableArray<ConfigurationReadStamp> readSet, bool canExecute)
    {
        var assets = graph.Assets.Select(item => new CompiledProjectAsset(item.Name, item.Kind,
            new($"blobs/content/{item.Sha256}.bin", item.Content.LongLength, item.Sha256), item.References)).ToImmutableArray();
        var names = CompilationGraph.RequirePreview(graph.PreviewIndex, assets.Select(item => (item.Name, item.Kind, item.References)));
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(new
        {
            source = source.Fingerprint(), consumer = consumer.Metadata, provider = provider.Metadata,
            selection, readSet, assets, graph.RootIndex, graph.ExecutionView, graph.CanExecute, graph.PreviewIndex,
            graph.ResourceTrees, graph.ProtectedInputs, graph.InitializationOccurrences
        }, null)));
        return new(source.IsScriptAuthority ? source.Script.Id : source.Binding.Id, source.IsScriptAuthority,
            source.IsScriptAuthority ? source.Script.Revision : source.Binding.Revision, source.Script.Revision,
            source.Root.Id, source.Root.Revision, source.RootIdentity, consumer.Metadata, provider.Metadata, readSet,
            assets, fingerprint, canExecute, graph.PreviewIndex)
            { Draft = source.Draft, Contents = graph.Assets.Where(item => names.Contains(item.Name)).ToImmutableDictionary(item => item.Name,
                item => item.Content.ToArray(), StringComparer.Ordinal) };
    }
}
