using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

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
