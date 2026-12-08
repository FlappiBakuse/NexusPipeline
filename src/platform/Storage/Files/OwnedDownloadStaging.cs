using System.Runtime.Versioning;
using System.Security.Cryptography;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;

namespace NexusPipeline.Platform.Storage;

[SupportedOSPlatform("windows")]
internal sealed class OwnedDownloadStaging : IDisposable
{
    private readonly RuntimeInstance _instance;
    private readonly InstanceLease _lease;
    private readonly ResourceOperationLease _root;
    private readonly PhysicalObjectIdentity _parentIdentity, _identity;
    private readonly long _sizeBytes;
    private readonly string _sha256, _invalidCode;
    private FileStream? _stream;
    private bool _disposed, _transferred, _stagingRemoved;
    internal string ArchivePath { get; }

    private OwnedDownloadStaging(RuntimeInstance instance, InstanceLease lease,
        ResourceOperationLease root, string path, FileStream stream,
        long sizeBytes, string sha256, string invalidCode)
    {
        _instance = instance; _lease = lease; _root = root;
        ArchivePath = path; _stream = stream; _sizeBytes = sizeBytes; _sha256 = sha256; _invalidCode = invalidCode;
        _parentIdentity = PhysicalObjectIdentity.Read(Path.GetDirectoryName(path)!);
        _identity = PhysicalObjectIdentity.Read(stream.SafeFileHandle);
    }

    internal static async Task<OwnedDownloadStaging> Receive(RuntimeInstance instance, InstanceLease lease,
        ResourceLeaseManager resources, string name, long sizeBytes, string sha256, string invalidCode,
        string cleanupCode, Func<Stream, CancellationToken, Task> transfer, CancellationToken cancellation)
    {
        lease.VerifyHeld(instance); cancellation.ThrowIfCancellationRequested();
        var layout = new RuntimeLayout(instance);
        var staging = PathGuard.Resolve(layout.Temp, layout.Downloads);
        Directory.CreateDirectory(staging);
        PhysicalPathPolicy.ValidateRelativePath(name);
        if (name.Contains('/')) throw new IOException(invalidCode);
        var parent = PathGuard.Resolve(staging, name);
        var path = PathGuard.Resolve(parent, "payload.zip");
        var root = resources.TryAcquire(Guid.NewGuid(),
            PathResourceClaims.Read(parent, ResourceClaimMode.Mutation, includeDescendants: true)).Lease
            ?? throw new IOException(invalidCode);
        FileStream? stream = null;
        OwnedDownloadStaging? owned = null;
        var created = false;
        try
        {
            ExclusiveDirectory.Create(parent);
            created = true;
            stream = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
            owned = new(instance, lease, root, path, stream, sizeBytes, sha256, invalidCode);
            await transfer(stream, cancellation).ConfigureAwait(false);
            lease.VerifyHeld(instance); cancellation.ThrowIfCancellationRequested();
            stream.Flush(); stream.Position = 0;
            if (stream.Length != sizeBytes || Convert.ToHexStringLower(SHA256.HashData(stream)) != sha256) throw owned.Invalid();
            var identity = PhysicalObjectIdentity.Read(stream.SafeFileHandle);
            stream.Dispose(); owned._stream = null;
            owned._stream = File.OpenRead(PathGuard.Resolve(parent, path));
            if (PhysicalObjectIdentity.Read(owned._stream.SafeFileHandle) != identity ||
                PhysicalObjectIdentity.Read(path) != identity || identity != owned._identity) throw owned.Invalid();
            PhysicalObjectIdentity.RequireSingleLink(path);
            return owned;
        }
        catch (Exception failure)
        {
            if (owned is not null)
            {
                try { owned.Dispose(); }
                catch (Exception cleanup) { throw new AggregateException(cleanupCode, failure, cleanup); }
            }
            else
            {
                var cleanup = new CleanupFailures();
                cleanup.Attempt(() => stream?.Dispose());
                if (stream is not null) cleanup.Attempt(() => File.Delete(PathGuard.Resolve(parent, path)));
                if (created) cleanup.Attempt(() => Directory.Delete(PathGuard.Resolve(staging, parent)));
                cleanup.Attempt(root.Dispose);
                cleanup.Preserve(failure);
            }
            throw;
        }
    }

    internal void RequireOwned()
    {
        _lease.VerifyHeld(_instance);
        if (_disposed || _transferred || _stream is null || !_root.IsActive ||
            PhysicalObjectIdentity.Read(_stream.SafeFileHandle) != _identity || _stream.Length != _sizeBytes) throw Invalid();
    }

    internal FileStream OpenRead()
    {
        RequireOwned();
        var input = File.OpenRead(PathGuard.Resolve(new RuntimeLayout(_instance).Downloads, ArchivePath));
        if (PhysicalObjectIdentity.Read(input.SafeFileHandle) == _identity) return input;
        input.Dispose(); throw Invalid();
    }

    internal bool TryTransferTo(string destination, CancellationToken cancellation)
    {
        RequireOwned(); cancellation.ThrowIfCancellationRequested();
        _stream!.Dispose(); _stream = null;
        _stream = new FileStream(PathGuard.Resolve(new RuntimeLayout(_instance).Downloads, ArchivePath),
            FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (PhysicalObjectIdentity.Read(_stream.SafeFileHandle) != _identity || _stream.Length != _sizeBytes ||
            Convert.ToHexStringLower(SHA256.HashData(_stream)) != _sha256) throw Invalid();
        try
        {
            if (PhysicalObjectIdentity.Read(ArchivePath) != _identity) throw Invalid();
            File.Move(PathGuard.Resolve(new RuntimeLayout(_instance).Downloads, ArchivePath),
                PathGuard.Resolve(_instance.RuntimeRoot, destination));
        }
        catch (IOException error) when (error.HResult is unchecked((int)0x80070050) or unchecked((int)0x800700B7))
        {
            if (PhysicalObjectIdentity.Read(ArchivePath) != _identity) throw;
            return false;
        }
        _transferred = true;
        _stream.Dispose(); _stream = null;
        return true;
    }

    internal void CompleteTransfer()
    {
        if (!_transferred) throw Invalid();
        RemoveDirectory();
    }

    private void RemoveDirectory()
    {
        if (_stagingRemoved) return;
        var directory = PathGuard.Resolve(new RuntimeLayout(_instance).Downloads, Path.GetDirectoryName(ArchivePath)!);
        if (PhysicalObjectIdentity.Read(directory) != _parentIdentity) throw Invalid();
        Directory.Delete(directory);
        _stagingRemoved = true;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_transferred) { _stream?.Dispose(); _stream = null; RemoveDirectory(); return; }
            var path = PathGuard.Resolve(new RuntimeLayout(_instance).Downloads, ArchivePath);
            try
            {
                _lease.VerifyHeld(_instance);
                if (!_root.IsActive || _stream is not { } stream ||
                    PhysicalObjectIdentity.Read(stream.SafeFileHandle) != _identity ||
                    PhysicalObjectIdentity.Read(path) != _identity ||
                    PhysicalObjectIdentity.Read(Path.GetDirectoryName(path)!) != _parentIdentity) throw Invalid();
            }
            finally { _stream?.Dispose(); _stream = null; }
            File.Delete(path);
            RemoveDirectory();
        }
        finally { _root.Dispose(); }
    }

    private IOException Invalid() => new(_invalidCode);
}
