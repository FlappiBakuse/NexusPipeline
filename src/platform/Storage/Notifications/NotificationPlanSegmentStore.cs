using System.Runtime.Versioning;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Platform.Storage.Notifications;

[SupportedOSPlatform("windows")]
internal sealed class NotificationPlanSegmentStore
{
    private readonly RuntimeInstance _instance;
    internal string DirectoryPath { get; }

    internal NotificationPlanSegmentStore(RuntimeInstance instance, ContractReader contracts)
    {
        _instance = new InstanceRoot(contracts).OpenExisting(instance.RuntimeRoot);
        if (_instance != instance) throw new IOException("notification_plan_segment_instance_unbound");
        DirectoryPath = Path.Combine(instance.RuntimeRoot, "blobs", "notification-plans");
    }

    internal NotificationPlanSegmentReference Persist(IEnumerable<NotificationPlanRecord> records)
    {
        using var held = PersistAndHold(records, out var reference);
        return reference;
    }

    internal VerifiedNotificationPlanSegment PersistAndHold(IEnumerable<NotificationPlanRecord> records,
        out NotificationPlanSegmentReference reference, NotificationPlanLease? retainedDirectory = null)
    {
        var encoded = NotificationPlanSegment.Encode(_instance.InstanceId, records);
        reference = encoded.Reference;
        var directoryPath = PhysicalPathPolicy.NormalizeWithoutLinks(DirectoryPath);
        if (retainedDirectory is null) Directory.CreateDirectory(directoryPath);
        var directory = retainedDirectory?.Retain() ?? StableDirectoryLease.Acquire(directoryPath);
        try
        {
            var target = Path.Combine(_instance.RuntimeRoot, reference.RelativePath);
            return File.Exists(target) ? OpenInside(reference, target, null, directory) : Publish(encoded, target, directory);
        }
        catch { directory.Dispose(); throw; }
    }

    private VerifiedNotificationPlanSegment Publish(NotificationPlanSegmentBytes encoded, string target, IDisposable directory)
    {
        var staging = Path.Combine(DirectoryPath, "." + Guid.NewGuid().ToString("N") + ".staging");
        PhysicalObjectIdentity? identity = null;
        try
        {
            using (var output = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                identity = PhysicalObjectIdentity.Read(output.SafeFileHandle);
                output.Write(encoded.Bytes);
                output.Flush(flushToDisk: true);
            }
            using var staged = new FileStream(staging, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (PhysicalObjectIdentity.Read(staged.SafeFileHandle) != identity || PhysicalObjectIdentity.Read(staging) != identity)
                throw new IOException("notification_plan_staging_changed");
            var expected = identity;
            try { File.Move(staging, target, overwrite: false); }
            catch (IOException) when (File.Exists(target)) { expected = null; }
            return OpenInside(encoded.Reference, target, expected, directory);
        }
        finally
        {
            if (identity is not null && File.Exists(staging) && PhysicalObjectIdentity.Read(staging) == identity)
                File.Delete(staging);
        }
    }

    internal VerifiedNotificationPlanSegment Open(NotificationPlanSegmentReference reference)
    {
        NotificationPlanSegment.RequireReference(reference);
        var lease = StableDirectoryLease.Acquire(DirectoryPath);
        try { return OpenInside(reference, Path.Combine(_instance.RuntimeRoot, reference.RelativePath), null, lease); }
        catch { lease.Dispose(); throw; }
    }

    internal VerifiedNotificationPlanSegment OpenInNamespace(NotificationPlanSegmentReference reference, NotificationPlanLease directory)
    {
        NotificationPlanSegment.RequireReference(reference);
        var protection = directory.Retain();
        try { return OpenInside(reference, Path.Combine(_instance.RuntimeRoot, reference.RelativePath), null, protection); }
        catch { protection.Dispose(); throw; }
    }

    private VerifiedNotificationPlanSegment OpenInside(NotificationPlanSegmentReference reference, string path,
        PhysicalObjectIdentity? expected, IDisposable lease)
    {
        var input = PhysicalObjectIdentity.OpenContentRead(path);
        try
        {
            var identity = PhysicalObjectIdentity.Read(input.SafeFileHandle);
            if (expected is not null && identity != expected || input.Length != reference.SizeBytes)
                throw new IOException("notification_plan_segment_file_unbound");
            var bytes = new byte[reference.SizeBytes];
            input.ReadExactly(bytes);
            var members = NotificationPlanSegment.Verify(_instance.InstanceId, reference, bytes);
            return new VerifiedNotificationPlanSegment(input, lease, bytes, members);
        }
        catch { input.Dispose(); throw; }
    }
}

internal sealed class VerifiedNotificationPlanSegment(FileStream input, IDisposable? directory, byte[] bytes,
    IReadOnlyDictionary<BlobReference, Range> members) : IDisposable
{
    private readonly NotificationPlanLease _lifetime = new(() =>
    {
        try { input.Dispose(); } finally { directory?.Dispose(); }
    });
    private byte[]? _bytes = bytes;
    internal IReadOnlyDictionary<BlobReference, Range> Members { get; } = members;

    internal ReadOnlyMemory<byte> Read(BlobReference reference)
    {
        ObjectDisposedException.ThrowIf(_lifetime.Released, this);
        if (!Members.TryGetValue(reference, out var range)) throw new IOException("notification_plan_segment_member_unbound");
        if (Volatile.Read(ref _bytes) is { } cached) return cached.AsMemory()[range];
        var (offset, length) = range.GetOffsetAndLength(checked((int)input.Length));
        var data = new byte[length];
        lock (input)
        {
            input.Position = offset;
            input.ReadExactly(data);
        }
        return data;
    }

    internal void ReleaseReadBuffer() => Interlocked.Exchange(ref _bytes, null);

    internal IDisposable Retain() => _lifetime.Retain();

    public void Dispose() => _lifetime.Dispose();
}

internal sealed class NotificationPlanLease(Action release) : IDisposable
{
    private int _references = 1;
    private int _ownerDisposed;
    internal bool Released => Volatile.Read(ref _references) == 0;

    internal IDisposable Retain()
    {
        int count;
        do
        {
            count = Volatile.Read(ref _references);
            ObjectDisposedException.ThrowIf(count == 0, this);
        } while (Interlocked.CompareExchange(ref _references, count + 1, count) != count);
        return new Retained(this);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _ownerDisposed, 1) == 0) Release();
    }

    private void Release()
    {
        if (Interlocked.Decrement(ref _references) == 0) release();
    }

    private sealed class Retained(NotificationPlanLease owner) : IDisposable
    {
        private NotificationPlanLease? _owner = owner;
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release();
    }
}
