using System.Text.Json;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed record ProviderOutputArchive(string Format, int Version, StepEvidenceBinding Binding,
    BlobReference Closure, ArchivedFileTree Tree);

internal static class ProviderWorkspaceOutput
{
    private const string Format = "nexus.execution.provider-output";
    private const long MaximumBytes = 64L * 1024 * 1024;

    internal static BlobReference Capture(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        StepEvidenceBinding binding, ExecutionWorkspace grant, Action<BlobReference> hold, CancellationToken cancellation)
    {
        var closure = new StepEvidenceReader(instance, database, contracts).ClosureReference(binding);
        if (new JobClosureStore(instance, database, contracts).ReadForExecutionEvidence(binding.ParentJournalId,
            binding.WriterId, binding.JobName, binding.SessionId, null) is not { WasExecuted: true }) throw Invalid();
        using var root = StableDirectoryLease.Acquire(grant.Path);
        if (PhysicalObjectIdentity.Read(grant.Path) != new PhysicalObjectIdentity(grant.Identity.VolumeSerial, grant.Identity.FileId)) throw Invalid();
        var path = Path.Combine(grant.Path, "outputs");
        using var output = StableDirectoryLease.Acquire(path);
        if (PhysicalObjectIdentity.Read(path) != new PhysicalObjectIdentity(grant.OutputIdentity.VolumeSerial, grant.OutputIdentity.FileId)) throw Invalid();
        RequireTree(path, cancellation);
        var blobs = new RuntimePayloadStore(instance, contracts);
        var tree = new RuntimeTreeTransfer(new(new(256, MaximumBytes)), blobs).Capture(path, cancellation);
        var document = new ProviderOutputArchive(Format, 1, binding, closure, tree);
        Validate(instance, database, contracts, document, binding, closure, verifyContents: true);
        foreach (var reference in tree.Contents) hold(reference);
        var result = blobs.PersistPlan(BoundedJson.Serialize(document, StepResultCodec.Options)); hold(result); return result;
    }

    internal static IReadOnlyList<BlobReference> Read(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        StepEvidenceBinding binding, BlobReference reference, BlobReference closure, bool verifyContents)
    {
        StepEvidenceCodec.Plan(reference);
        var blobs = new RuntimePayloadStore(instance, contracts);
        using var input = blobs.OpenVerified(reference); var bytes = new byte[checked((int)input.Length)]; input.ReadExactly(bytes);
        using var parsed = StrictJson.Parse(bytes);
        var document = StrictJson.DecodeExact<ProviderOutputArchive>(parsed.RootElement, StepResultCodec.Options) ?? throw Invalid();
        Validate(instance, database, contracts, document, binding, closure, verifyContents);
        return new[] { reference }.Concat(document.Tree.Contents).ToArray();
    }

    private static void Validate(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        ProviderOutputArchive document, StepEvidenceBinding binding, BlobReference closure, bool verifyContents)
    {
        if (document.Format != Format || document.Version != 1 || document.Binding != binding ||
            document.Closure != closure || document.Tree is null || document.Tree.Snapshot.Shape != FileObjectKind.Directory ||
            document.Tree.Snapshot.Entries.Count > 256 || document.Tree.Snapshot.Entries.Sum(entry => entry.SizeBytes) > MaximumBytes) throw Invalid();
        RuntimeTreeTransfer.ValidateArchive(document.Tree);
        if (closure != new StepEvidenceReader(instance, database, contracts).ClosureReference(binding) ||
            new JobClosureStore(instance, database, contracts).ReadForExecutionEvidence(binding.ParentJournalId,
                binding.WriterId, binding.JobName, binding.SessionId, null) is not { WasExecuted: true }) throw Invalid();
        if (!verifyContents) return;
        var blobs = new RuntimePayloadStore(instance, contracts);
        foreach (var content in document.Tree.Contents) using (blobs.OpenVerified(content)) { }
    }
    private static void RequireTree(string root, CancellationToken cancellation)
    {
        var pending = new Stack<string>(); pending.Push(PhysicalPathPolicy.NormalizeWithoutLinks(root));
        var count = 1; long bytes = 0;
        while (pending.Count > 0)
            foreach (var entry in Directory.EnumerateFileSystemEntries(pending.Pop()))
            {
                cancellation.ThrowIfCancellationRequested();
                if (++count > 256) throw Invalid();
                var path = PhysicalPathPolicy.NormalizeWithoutLinks(entry);
                if (Directory.Exists(path)) pending.Push(path);
                else
                {
                    PhysicalObjectIdentity.RequireSingleLink(path); bytes = checked(bytes + new FileInfo(path).Length);
                    if (bytes > MaximumBytes) throw Invalid();
                }
            }
    }
    private static IOException Invalid() => new("execution_provider_output_unbound");
}
