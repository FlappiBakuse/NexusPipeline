using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage;

public sealed record BlobReference(string RelativePath, long SizeBytes, string Sha256)
{
    // These identifiers are part of the existing wire schemas. The storage owner resolves them.
    internal static BlobReference Plan(string digest, long size) => new($"blobs/plans/{digest}.json", size, digest);
    internal static BlobReference Content(string digest, long size) => new($"blobs/content/{digest}.bin", size, digest);

    internal bool HasValidDigest() => FileTreePolicy.Digest(Sha256);
}

public sealed class RuntimePayloadStore
{
    internal RuntimeInstance Instance { get; }
    private readonly RuntimePayloadRows _rows;
    private readonly RuntimeFilePayloads _files;

    public RuntimePayloadStore(RuntimeInstance instance, ContractReader contracts)
    {
        Instance = new InstanceRoot(contracts).OpenExisting(instance.RuntimeRoot);
        if (instance.InstanceId != Instance.InstanceId) throw new IOException("runtime_identity_mismatch");
        _rows = new(Instance);
        _files = new(RuntimeFilePayloads.DirectoryFor(Instance), ".bin");
    }

    public BlobReference PersistPlan(ReadOnlyMemory<byte> bytes) => _rows.Save(bytes, json: true);

    internal static BlobReference PlanReference(RuntimeInstance instance, string path, string digest) =>
        new RuntimePayloadRows(instance).PlanReference(path, digest);

    public BlobReference PersistContent(ReadOnlyMemory<byte> content, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return _rows.Save(content, json: false);
    }

    public BlobReference PersistContent(string sourcePath, FileTreeEntry expected, CancellationToken cancellation)
    {
        if (expected.Kind != FileObjectKind.File || expected.SizeBytes < 0 || expected.Sha256 is null)
            throw new ArgumentException("A frozen file entry is required");
        using var source = RuntimeFilePayloads.OpenSource(sourcePath);
        var reference = BlobReference.Content(expected.Sha256, expected.SizeBytes);
        PersistContent(source, reference, cancellation);
        return reference;
    }

    internal void PersistContent(Stream source, BlobReference reference, CancellationToken cancellation) =>
        _files.Save(source, reference.SizeBytes, reference, cancellation);

    internal BlobReference CaptureFile(FileStream source, long length, CancellationToken cancellation) =>
        _files.Save(source, length, expected: null, cancellation);

    public Stream OpenVerified(BlobReference reference)
    {
        if (!reference.HasValidDigest()) throw new IOException("runtime_payload_reference_invalid");
        if (reference.RelativePath == BlobReference.Content(reference.Sha256, reference.SizeBytes).RelativePath &&
            (_files.TryOpen(reference, true) ?? StorageRuntimeServices.Current.OpenPackage(Instance, reference)) is { } file) return file;
        if (_rows.Find(reference) is { } bytes) return new MemoryStream(bytes, writable: false);
        throw new FileNotFoundException("runtime_payload_missing");
    }

    public void Verify(BlobReference reference)
    {
        using var input = OpenVerified(reference);
    }

    internal static string FilePath(RuntimeInstance instance, BlobReference reference) =>
        new RuntimeFilePayloads(RuntimeFilePayloads.DirectoryFor(instance), ".bin").PathFor(reference);

    internal void WriteFile(BlobReference reference, string path, CancellationToken cancellation)
    {
        using Stream input = _files.TryOpen(reference, verifyDigest: false) ?? OpenVerified(reference);
        var parent = Path.GetDirectoryName(path)!;
        path = PathGuard.Resolve(parent, path);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.SequentialScan);
        try
        {
            if (RuntimeFilePayloads.Copy(input, output, reference.SizeBytes, cancellation) != reference.Sha256)
                throw new IOException("runtime_file_payload_digest_mismatch");
        }
        catch
        {
            output.Dispose();
            File.Delete(PathGuard.Resolve(parent, path));
            throw;
        }
    }

    internal void RestoreTree(ArchivedFileTree archive, string requestedDestination, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        archive = archive with { Snapshot = archive.Snapshot with { Entries = Array.AsReadOnly(archive.Snapshot.Entries.ToArray()) },
            Contents = Array.AsReadOnly(archive.Contents.ToArray()) };
        var destination = PathGuard.Resolve(requestedDestination, requestedDestination);
        if (OwnedDirectoryTree.Attributes(destination) is not null) throw new IOException("file_tree_destination_not_empty");
        ArchivedFileTree.Validate(archive);
        var contents = archive.Contents.ToDictionary(blob => blob.Sha256, StringComparer.Ordinal);
        if (archive.Snapshot.Shape == FileObjectKind.Missing) return;
        if (archive.Snapshot.Shape == FileObjectKind.File)
        {
            WriteFile(contents[archive.Snapshot.Entries[0].Sha256!], destination, cancellationToken);
            return;
        }
        ExclusiveDirectory.Create(destination);
        var identity = PhysicalObjectIdentity.Read(destination);
        try
        {
            foreach (var entry in archive.Snapshot.Entries.Where(entry => entry.RelativePath.Length != 0)
                .OrderBy(entry => entry.RelativePath.Count(character => character == '/')))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var path = PathGuard.Resolve(destination, entry.RelativePath);
                if (entry.Kind == FileObjectKind.Directory) ExclusiveDirectory.Create(path);
                else WriteFile(contents[entry.Sha256!], path, cancellationToken);
            }
        }
        catch (Exception error)
        {
            var cleanup = new CleanupFailures();
            cleanup.Attempt(() =>
            {
                if (PhysicalObjectIdentity.Read(destination) == identity) OwnedDirectoryTree.DeleteDirectory(destination);
            });
            cleanup.Preserve(error);
            throw;
        }
    }
}
