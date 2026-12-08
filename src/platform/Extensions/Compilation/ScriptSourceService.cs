using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Compilation;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Extensibility.State;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
internal sealed class ScriptSourceService(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
    ResourceLeaseManager resources, ContractReader contracts, PayloadApplyRoots roots, ExtensionActivator activator)
{
    internal bool IsRootDirectory(string rootPath, Action requireCaller, CancellationToken cancellation)
    {
        void Current()
        {
            cancellation.ThrowIfCancellationRequested(); requireCaller(); lease.VerifyHeld(instance);
        }
        Current();
        bool exists;
        try { exists = Directory.Exists(PhysicalPathPolicy.NormalizeWithoutLinks(rootPath)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { exists = false; }
        Current();
        return exists;
    }

    internal ValueTask<ScriptSource> DiscoverAsync(Guid operationId, string extensionId, long revision,
        string rootPath, Action requireCaller, CancellationToken cancellation, bool edit) =>
        UseAsync(operationId, extensionId, revision, rootPath, requireCaller, cancellation, (result, _) => result, edit, null);

    internal (long Revision, bool ExclusiveInUserSession) ReadEditorPolicy(string extensionId)
    {
        using var installed = new ProjectCompilerInstallation(instance, database, contracts, roots, activator, extensionId);
        return (installed.Metadata.Revision, installed.Manifest.Specialized?.ExclusiveProgramInUserSession == true);
    }

    internal ValueTask<T> UseAsync<T>(Guid operationId, string extensionId, long revision,
        string rootPath, Action requireCaller, CancellationToken cancellation, Func<ScriptSource, Action, T> consume,
        bool edit, ResourceOperationLease? owner) =>
        UseAsync(operationId, extensionId, revision, rootPath, requireCaller, cancellation, consume, edit, owner, TimeSpan.FromSeconds(10));

    internal async ValueTask<T> UseAsync<T>(Guid operationId, string extensionId, long revision,
        string rootPath, Action requireCaller, CancellationToken cancellation, Func<ScriptSource, Action, T> consume,
        bool edit, ResourceOperationLease? owner, TimeSpan discoveryTimeout)
    {
        requireCaller(); lease.VerifyHeld(instance); cancellation.ThrowIfCancellationRequested();
        using var use = resources.TryAcquire(operationId, [new("extension:" + extensionId, ResourceClaimMode.Reference),
            new("settings:host", ResourceClaimMode.Reference), new("runtime:payloads", ResourceClaimMode.Reference)]).Lease
            ?? throw new IOException("script_source_extension_busy");
        using var installed = new ProjectCompilerInstallation(instance, database, contracts, roots, activator, extensionId);
        if (installed.Metadata.Revision != revision) throw new IOException("script_source_extension_changed");
        void Current()
        {
            cancellation.ThrowIfCancellationRequested(); requireCaller(); lease.VerifyHeld(instance);
            if (!use.IsActive) throw new IOException("script_source_owner_ended");
            installed.RequireActive();
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(discoveryTimeout);
        using var source = OpenSource(rootPath, Current, deadline, cancellation, owner);
        var result = await activator.RequirePublishedRuntime(extensionId).InvokeAdapterAsync(use, Current,
            (adapter, current) =>
            {
                void Check() { Current(); current(); }
                void CheckDiscovery() { deadline.Token.ThrowIfCancellationRequested(); Check(); }
                var response = RunDiscovery(adapter, installed, source, operationId, extensionId, edit, deadline, cancellation, CheckDiscovery);
                deadline.CancelAfter(Timeout.InfiniteTimeSpan);
                if (deadline.IsCancellationRequested && !cancellation.IsCancellationRequested)
                    throw new IOException("task_script_timeout");
                source.EndDiscoveryDeadline(cancellation);
                return ValueTask.FromResult(consume(response, () => { source.RequireCurrent(); installed.RequireCurrent(); Check(); }));
            });
        return result;
    }

    private ScriptSourceDirectory OpenSource(string rootPath, Action current, CancellationTokenSource deadline,
        CancellationToken cancellation, ResourceOperationLease? owner)
    {
        try { return new ScriptSourceDirectory(rootPath, resources, current, deadline.Token, owner); }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            throw new IOException("task_script_timeout", error);
        }
    }

    private static ScriptSource RunDiscovery(TaskAdapterExecutor adapter, ProjectCompilerInstallation installed,
        ScriptSourceDirectory source, Guid operationId, string extensionId, bool edit, CancellationTokenSource deadline,
        CancellationToken cancellation, Action checkDiscovery)
    {
        try
        {
            var response = adapter.DiscoverSource(operationId, extensionId,
                path => { checkDiscovery(); return source.List(path); },
                path => { checkDiscovery(); return source.Read(path); }, deadline.Token, edit);
            Validate(response, source, installed.Manifest.Specialized?.Compiler is not null);
            if ((response.Editor?.ExclusiveProgram == true || response.Candidates!.Any(candidate => candidate.ExclusiveProgram == true)) &&
                installed.Manifest.Specialized?.ExclusiveProgram != true)
                throw Invalid();
            source.RequireCurrent(); installed.RequireCurrent(); checkDiscovery();
            return response;
        }
        catch (OperationCanceledException error) when (deadline.IsCancellationRequested && !cancellation.IsCancellationRequested)
        {
            throw new IOException("task_script_timeout", error);
        }
    }

    private static void Validate(ScriptSource response, ScriptSourceDirectory source, bool compiled)
    {
        if (response.Editor is { } editor)
        {
            source.RequireFile(editor.Executable);
            foreach (var scope in editor.Scopes) PhysicalPathPolicy.ValidateRelativePath(scope);
            if (response.Purpose != "edit" || compiled || editor.Arguments.Any(argument => argument.Contains('\0')) ||
                editor.Scopes.Any(scope => Within(scope, editor.Executable) ||
                    editor.Scopes.Any(other => scope != other && Within(scope, other)))) throw Invalid();
        }
        var rows = response.Candidates!;
        if (rows.Select(row => row.CandidateId).Distinct(StringComparer.Ordinal).Count() != rows.Count) throw Invalid();
        foreach (var row in rows)
        {
            if (row.Title.Any(char.IsControl) || row.CandidateId.Any(char.IsControl) ||
                row.Arguments.Any(value => value.Any(character => character == '\0')) ||
                row.Resources.Select(item => item.ResourceId).Distinct(StringComparer.Ordinal).Count() != row.Resources.Count ||
                row.Resources.Select(item => item.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() !=
                    row.Resources.Count || row.ProjectSelection is not null && !compiled) throw Invalid();
            source.RequireFile(row.Executable);
            foreach (var resource in row.Resources)
            {
                source.RequireFile(resource.Path);
                if (response.Editor is { } bound && !bound.Scopes.Any(scope => Within(scope, resource.Path))) throw Invalid();
            }
            if (row.Instance is not null && (response.Purpose != "edit" || row.Resources.Count != 1)) throw Invalid();
            if (row.IsolationPath is { } isolation)
            {
                PhysicalPathPolicy.ValidateRelativePath(isolation);
                if (response.Editor is not { } bound || !bound.Scopes.Any(scope => Within(scope, isolation)) ||
                    !row.Resources.Any(resource => Within(isolation, resource.Path))) throw Invalid();
            }
            foreach (var path in row.LogPaths) PhysicalPathPolicy.ValidateRelativePath(path.Replace('*', 'x').Replace('?', 'x'));
        }
    }
    private static bool Within(string parent, string path) => parent.Equals(path, StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith(parent + "/", StringComparison.OrdinalIgnoreCase);
    private static IOException Invalid() => new("script_source_candidate_invalid");
}

[SupportedOSPlatform("windows")]
internal sealed class ScriptSourcePort : ISelectedSource, IDisposable
{
    private readonly SelectedSourcePort _files;
    private readonly SourceConfiguration[] _configurations;
    private readonly Action _requireCurrent;
    private readonly CancellationToken _lifetime;
    private bool _disposed;

    internal ScriptSourcePort(SelectedProjectSource source, Action requireCurrent, CancellationToken lifetime)
    {
        if (!source.IsScriptAuthority) throw new IOException("project_script_authority_required");
        _requireCurrent = requireCurrent; _lifetime = lifetime;
        _files = new(source, requireCurrent, lifetime, null);
        var mounts = new List<SourceConfiguration>();
        foreach (var declaration in source.Script.AdapterResources)
        {
            Check();
            var target = source.Script.ConfigurationPaths[declaration.DeclarationIndex];
            if (target.RootId != source.Script.RootId) throw new IOException("project_configuration_root_unbound");
            var captured = source.InspectResource(target.RelativePath, lifetime);
            if (captured.Archive.Snapshot.Entries.Count > 4096 || captured.Archive.Snapshot.Entries.Sum(item => item.SizeBytes) > 32 * 1024 * 1024)
                throw new IOException("project_configuration_source_limit");
            var contract = AdapterConfigurationPolicy.Contract(source.Script, declaration);
            var snapshot = Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(captured.Archive.Snapshot, null)));
            mounts.Add(new(declaration.ResourceId, target.RelativePath, source.Script.Revision, contract.Revision,
                contract.DefinitionSha256, snapshot, captured.Archive.Snapshot.Shape == FileObjectKind.File ? SourceEntryKind.File : SourceEntryKind.Directory,
                false, null));
        }
        _configurations = mounts.ToArray();
        source.RequireCurrent();
    }

    public IReadOnlyList<SourceConfiguration> Configurations
    { get { Check(); return Array.AsReadOnly(_configurations); } }
    public ValueTask<SourceDirectory> ListAsync(string relativeDirectory, CancellationToken cancellationToken)
    { Check(); return _files.ListAsync(relativeDirectory, cancellationToken); }
    public ValueTask<SourceFile?> ReadAsync(string relativePath, CancellationToken cancellationToken)
    { Check(); return _files.ReadAsync(relativePath, cancellationToken); }
    private void Check()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _lifetime.ThrowIfCancellationRequested(); _requireCurrent();
    }
    public void Dispose() { _disposed = true; _files.Dispose(); }
}

[SupportedOSPlatform("windows")]
internal sealed class ScriptSourceDirectory : IDisposable
{
    private sealed record Entry(string Name, string Kind, PhysicalObjectIdentity Identity);
    private readonly string root;
    private readonly PhysicalObjectIdentity identity;
    private readonly ResourceLeaseManager resources;
    private readonly Action current;
    private CancellationToken cancellation;
    private readonly ResourceOperationLease? owner;
    private readonly Func<string, IEnumerable<string>> enumerate;
    private readonly Dictionary<string, Entry[]> directories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> files = new(StringComparer.Ordinal);
    private readonly List<IDisposable> held = [];
    private int entries;
    private long bytes;
    private bool disposed;

    internal ScriptSourceDirectory(string path, ResourceLeaseManager resources, Action current, CancellationToken cancellation,
        ResourceOperationLease? owner)
        : this(path, resources, current, cancellation, owner, Directory.EnumerateFileSystemEntries) { }

    internal ScriptSourceDirectory(string path, ResourceLeaseManager resources, Action current, CancellationToken cancellation,
        ResourceOperationLease? owner, Func<string, IEnumerable<string>> enumerate)
    {
        this.resources = resources; this.current = current; this.cancellation = cancellation; this.owner = owner;
        this.enumerate = enumerate;
        current(); cancellation.ThrowIfCancellationRequested();
        root = RunIo(() =>
        {
            var actual = PhysicalPathPolicy.NormalizeWithoutLinks(path);
            if (!Directory.Exists(actual)) throw new IOException("script_source_root_missing");
            return actual;
        });
        identity = RunIo(() => PhysicalObjectIdentity.Read(root));
        try { Hold(root); held.Add(RunIo(() => StableDirectoryLease.Acquire(root))); RequireCurrent(); }
        catch { Dispose(); throw; }
    }

    internal string List(string relative)
    {
        Check();
        var rows = Entries(relative);
        return JsonSerializer.Serialize(rows.Select(row => new { name = row.Name, kind = row.Kind }));
    }

    internal string Read(string relative)
    {
        Check(); RequireFile(relative);
        if (files.TryGetValue(relative, out var cached)) return cached;
        if (files.Count >= 128) throw Limit();
        var path = Resolve(relative); Hold(path);
        var input = RunIo(() => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.Asynchronous));
        try
        {
            var entry = Find(relative)!;
            var priorBytes = bytes;
            var content = RunIo(() =>
            {
                var length = input.Length;
                if (length > 8 * 1024 * 1024 || priorBytes + length > 32 * 1024 * 1024) throw Limit();
                if (PhysicalObjectIdentity.Read(input.SafeFileHandle) != entry.Identity) throw Changed();
                var buffer = new byte[checked((int)length)];
                for (var offset = 0; offset < buffer.Length; offset += 65536)
                {
                    cancellation.ThrowIfCancellationRequested();
                    input.ReadExactlyAsync(buffer.AsMemory(offset, Math.Min(65536, buffer.Length - offset)), cancellation)
                        .AsTask().GetAwaiter().GetResult();
                }
                return buffer;
            });
            var value = new UTF8Encoding(false, true).GetString(content);
            cancellation.ThrowIfCancellationRequested(); bytes += content.Length;
            held.Add(input); files.Add(relative, value); return value;
        }
        catch { input.Dispose(); throw; }
    }

    internal void RequireFile(string relative)
    {
        Check(); PhysicalPathPolicy.ValidateRelativePath(relative);
        if (Find(relative) is not { Kind: "file" }) throw new IOException("script_source_file_missing");
    }

    private Entry? Find(string relative)
    {
        var slash = relative.LastIndexOf('/'); var parent = slash < 0 ? "" : relative[..slash];
        var name = relative[(slash + 1)..];
        var entry = Entries(parent).SingleOrDefault(row => row.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (entry is not null && entry.Name != name) throw Changed();
        return entry;
    }

    private Entry[] Entries(string relative)
    {
        if (relative.Length != 0) PhysicalPathPolicy.ValidateRelativePath(relative);
        if (directories.TryGetValue(relative, out var cached)) return cached;
        if (directories.Count >= 128) throw Limit();
        if (relative.Length != 0 && Find(relative) is { } parent && parent.Kind != "directory") throw Changed();
        var path = Resolve(relative); Hold(path);
        if (RunIo(() => Directory.Exists(path))) held.Add(RunIo(() => StableDirectoryLease.Acquire(path)));
        var observed = Observe(path);
        entries += observed.Length;
        if (entries > 4096 || directories.Count >= 128) throw Limit();
        directories.Add(relative, observed); return observed;
    }

    private Entry[] Observe(string path) => RunIo(() =>
    {
        if (!Directory.Exists(path)) return [];
        var result = new List<Entry>();
        using var children = enumerate(path).GetEnumerator();
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!children.MoveNext()) break;
            cancellation.ThrowIfCancellationRequested();
            if (result.Count >= 4096) throw Limit();
            var actual = PhysicalPathPolicy.NormalizeWithoutLinks(children.Current);
            result.Add(new(Path.GetFileName(actual), Directory.Exists(actual) ? "directory" : "file", PhysicalObjectIdentity.Read(actual)));
        }
        return result.OrderBy(row => row.Name, StringComparer.Ordinal).ToArray();
    });

    private string Resolve(string relative) => relative.Length == 0 ? root :
        RunIo(() => PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar))));

    private void Hold(string path) => held.Add(ProjectReadLease.Acquire(resources,
        RunIo(() => PhysicalResourceAdmission.Read(path, ResourceClaimMode.Reference, includeDescendants: false)), owner));

    private void Check()
    {
        ObjectDisposedException.ThrowIf(disposed, this); cancellation.ThrowIfCancellationRequested(); current();
        if (RunIo(() => PhysicalObjectIdentity.Read(root)) != identity) throw Changed();
    }

    internal void EndDiscoveryDeadline(CancellationToken callerCancellation)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        cancellation = callerCancellation;
    }

    internal void RequireCurrent()
    {
        Check();
        foreach (var row in directories)
            if (!row.Value.SequenceEqual(Observe(Resolve(row.Key)))) throw Changed();
    }

    private T RunIo<T>(Func<T> operation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (!cancellation.CanBeCanceled) return operation();
        // Synchronous filesystem calls can block inside the OS. Keep ownership of the source
        // leases on the caller, and dispose any handle returned after that caller has timed out.
        var work = Task.Run(operation, cancellation);
        try { return work.WaitAsync(cancellation).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            _ = DisposeLateResultAsync(work);
            throw;
        }
    }

    private static async Task DisposeLateResultAsync<T>(Task<T> pending)
    {
        T result;
        try { result = await pending.ConfigureAwait(false); }
        catch (Exception) { return; } // The caller already observed cancellation.
        if (result is IDisposable disposable) disposable.Dispose();
    }

    public void Dispose()
    {
        if (disposed) return; disposed = true;
        for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose();
    }
    private static IOException Changed() => new("script_source_changed");
    private static IOException Limit() => new("script_source_limit");
}

internal sealed record ScriptProjectContext(Guid ScriptId, long ScriptRevision, string ExtensionId, string ProviderId,
    string CompilerId, string ScriptName, long SelectionRevision, JsonElement? Selection);

[SupportedOSPlatform("windows")]
internal sealed class ScriptProjectService(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
    ResourceLeaseManager resources, ContractReader contracts, PayloadApplyRoots roots, ExtensionActivator activator)
{
    internal ScriptProjectContext ReadContext(Guid scriptId, Action requireCaller, string? requiredProvider)
    {
        requireCaller(); lease.VerifyHeld(instance);
        var script = new AutomationDefinitionStore(database).Read().Scripts.SingleOrDefault(item => item.Id == scriptId)
            ?? throw new IOException("project_script_missing");
        var extension = script.ExtensionId ?? throw new IOException("project_compiler_declaration_required");
        using var consumerRoot = Hold(extension); using var consumer = Installation(extension);
        var use = ProjectCompilationService.RequireConsumer(consumer);
        if (requiredProvider is not null && requiredProvider != use.ExtensionId)
            throw new UnauthorizedAccessException("project_frontend_provider_unbound");
        using var providerRoot = Hold(use.ExtensionId); using var provider = Installation(use.ExtensionId);
        ProjectCompilationService.RequireProvider(provider, use.CompilerId);
        using var source = SelectedProjectSource.ForScript(instance, database, lease, resources, scriptId, script.Revision, extension, requireCaller);
        var choice = new ScriptChoiceStore(instance, database, lease, resources).Read(source, use.ExtensionId);
        source.RequireCurrent(); consumer.RequireCurrent(); provider.RequireCurrent(); requireCaller();
        return new(scriptId, script.Revision, extension, use.ExtensionId, use.CompilerId, script.Name, choice?.Revision ?? 0, choice?.Selection);
    }

    internal ValueTask<JsonElement> DiscoverAsync(Guid scriptId, long scriptRevision, string extensionId, JsonElement selection,
        Action requireCaller, CancellationToken cancellation)
    {
        ProjectCompilationService.RequireNonPreviewSelection(selection);
        return UseAsync(scriptId, scriptRevision, extensionId, requireCaller,
            async (compiler, source, _, _, current) =>
            {
                using var port = new SelectedSourcePort(source, current, cancellation, null);
                var result = await compiler.DiscoverAsync(port, selection, cancellation).ConfigureAwait(false);
                using var parsed = StrictJson.Parse(BoundedJson.Serialize(result, null, 262144));
                current(); source.RequireCurrent(); return parsed.RootElement.Clone();
            }, cancellation);
    }

    private ValueTask<T> CompileAsync<T>(Guid scriptId, long scriptRevision, string extensionId, JsonElement selection,
        Action requireCaller, Func<SelectedProjectSource, FrozenCompilation, ProjectCompilerInstallation, ProjectCompilerInstallation,
            Action, ValueTask<T>> publish, CancellationToken cancellation) =>
        UseAsync(scriptId, scriptRevision, extensionId, requireCaller, async (compiler, source, consumer, provider, current) =>
        {
            if (selection.ValueKind != JsonValueKind.Object) throw new IOException("project_selection_invalid");
            using var parsed = StrictJson.Parse(BoundedJson.Serialize(selection, null, 65536));
            using var port = new ScriptSourcePort(source, current, cancellation);
            var graph = CompilationGraph.Freeze(await compiler.CompileAsync(port, parsed.RootElement, cancellation).ConfigureAwait(false));
            current(); source.RequireCurrent();
            return await publish(source, graph, consumer, provider, current).ConfigureAwait(false);
        }, cancellation);

    internal ValueTask<T> PreviewAsync<T>(Guid scriptId, long scriptRevision, string extensionId, JsonElement selection,
        Action requireCaller, Func<SelectedProjectSource, FrozenCompilation, ProjectCompilerInstallation, ProjectCompilerInstallation,
            Action, ValueTask<T>> publish, CancellationToken cancellation) =>
        CompileAsync(scriptId, scriptRevision, extensionId, selection, requireCaller, publish, cancellation);

    internal ValueTask<DocumentCommit> SaveAsync(Guid operationId, string subject, Guid scriptId, long scriptRevision,
        long expectedRevision, string extensionId, JsonElement selection, Action requireCaller, CancellationToken cancellation,
        string? providerId)
    {
        requireCaller(); cancellation.ThrowIfCancellationRequested(); lease.VerifyHeld(instance);
        ProjectCompilationService.RequireNonPreviewSelection(selection);
        var expectedProvider = providerId ?? ReadContext(scriptId, requireCaller, null).ProviderId;
        if (ReadAccepted(operationId, subject, scriptId, scriptRevision, expectedRevision, extensionId, expectedProvider, selection, requireCaller) is { } saved)
            return ValueTask.FromResult(saved);
        return CompileAsync(scriptId, scriptRevision, extensionId, selection, requireCaller,
            (source, _, _, provider, current) => ValueTask.FromResult(new ScriptChoiceStore(instance, database, lease, resources)
                .Save(operationId, subject, expectedRevision, source, RequireProvider(provider), selection, current)), cancellation);

        string RequireProvider(ProjectCompilerInstallation actual) => actual.Metadata.ExtensionId == expectedProvider
            ? expectedProvider : throw new IOException("project_provider_changed");
    }

    internal DocumentCommit? ReadAccepted(Guid operationId, string subject, Guid scriptId, long scriptRevision,
        long expectedRevision, string extensionId, string providerId, JsonElement selection, Action requireCaller)
    {
        requireCaller(); lease.VerifyHeld(instance);
        ProjectCompilationService.RequireNonPreviewSelection(selection);
        var saved = new ScriptChoiceStore(instance, database, lease, resources).ReadAccepted(operationId, subject,
            scriptId, scriptRevision, expectedRevision, extensionId, providerId, selection);
        requireCaller(); return saved;
    }

    private async ValueTask<T> UseAsync<T>(Guid scriptId, long scriptRevision, string extensionId, Action requireCaller,
        Func<IProjectCompiler, SelectedProjectSource, ProjectCompilerInstallation, ProjectCompilerInstallation, Action, ValueTask<T>> consume,
        CancellationToken cancellation)
    {
        requireCaller(); cancellation.ThrowIfCancellationRequested(); lease.VerifyHeld(instance);
        using var consumerRoot = Hold(extensionId); using var consumer = Installation(extensionId);
        var use = ProjectCompilationService.RequireConsumer(consumer);
        using var providerRoot = Hold(use.ExtensionId); using var provider = Installation(use.ExtensionId);
        ProjectCompilationService.RequireProvider(provider, use.CompilerId);
        void Live()
        {
            cancellation.ThrowIfCancellationRequested(); requireCaller(); lease.VerifyHeld(instance);
            if (!consumerRoot.IsActive || !providerRoot.IsActive) throw new IOException("project_compiler_lease_ended");
            consumer.RequireActive(); provider.RequireActive();
        }
        using var source = SelectedProjectSource.ForScript(instance, database, lease, resources, scriptId, scriptRevision, extensionId, Live);
        return await activator.Compilers.UseAsync(use.ExtensionId, use.CompilerId, async (compiler, current) =>
        {
            void Check() { Live(); current(); }
            var result = await consume(compiler, source, consumer, provider, Check).ConfigureAwait(false);
            source.RequireCurrent(); consumer.RequireCurrent(); provider.RequireCurrent(); Check();
            return result;
        }, cancellation).ConfigureAwait(false);
    }

    private ResourceOperationLease Hold(string extensionId) => resources.TryAcquire(Guid.NewGuid(),
        [new("extension:" + extensionId, ResourceClaimMode.Reference), new("settings:host", ResourceClaimMode.Reference),
            new("runtime:payloads", ResourceClaimMode.Reference)]).Lease ?? throw new IOException("project_compiler_resources_unavailable");
    private ProjectCompilerInstallation Installation(string extensionId) => new(instance, database, contracts, roots, activator, extensionId);
}
