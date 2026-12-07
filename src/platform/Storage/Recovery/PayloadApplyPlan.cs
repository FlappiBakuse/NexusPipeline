using NexusPipeline.Core.Configuration;

namespace NexusPipeline.Platform.Storage.Recovery;

public enum PayloadAction { Install, Upgrade, Remove }
public sealed record PayloadApplyRoots
{
    public string HostPayloadRoot { get; }
    public string ExtensionPayloadRoot { get; }

    public PayloadApplyRoots(string HostPayloadRoot, string ExtensionPayloadRoot)
    {
        this.HostPayloadRoot = PhysicalPathPolicy.NormalizeWithoutLinks(Path.TrimEndingDirectorySeparator(HostPayloadRoot));
        this.ExtensionPayloadRoot = PhysicalPathPolicy.NormalizeWithoutLinks(Path.TrimEndingDirectorySeparator(ExtensionPayloadRoot));
    }

}
public sealed record FrozenPayloadApply(Guid InstanceId, Guid OperationId, Guid JournalId, JournalKind Kind,
    PayloadAction Action, string? ExtensionId, string TargetPath, PhysicalObjectIdentity ParentIdentity,
    ArchivedFileTree Before, ArchivedFileTree Candidate, IReadOnlyList<string> ResourceKeys)
{
    internal string RecordedTargetPath { get; } = TargetPath;
    public BlobReference? ExtensionSource { get; init; }
    public BlobReference? MaintenanceSource { get; init; }
}

public enum PayloadPersistencePoint { AcceptanceCommitted, JournalCreated, GateSealed, JournalFlushed, OutboxCommitted, SqlProjectionCommitted, PhysicalTreeMoved }
public interface IPayloadPersistenceObserver
{
    void Reached(PayloadPersistencePoint point, Guid journalId, long revision, JournalPhase phase);
}

public enum CleanupPersistencePoint { AcceptanceCommitted, JournalFlushed, SqlProjectionCommitted, FileRemoved, OutboxCommitted }

public interface ICleanupPersistenceObserver
{
    void Reached(CleanupPersistencePoint point, Guid journalId, long revision, JournalPhase phase);
}
