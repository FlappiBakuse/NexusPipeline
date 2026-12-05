using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Security.Principal;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Platform.Storage.Recovery;

internal sealed record FrozenJobClosure(Guid InstanceId, Guid OperationId, Guid WriterId, ProcessIdentity Creator,
    string JobName, int SessionId, ImmutableArray<Guid> JournalIds, ProcessIdentity? Root, ImmutableArray<ProcessIdentity> Family,
    bool WasExecuted, DateTimeOffset ClosedAt)
{
    internal long? RunElapsedMilliseconds { get; init; }
}

internal sealed class JobClosureCodec(RuntimeInstance instance)
{
    internal (BlobReference Reference, byte[] Bytes) Encode(FrozenJobClosure value)
    {
        var wire = new WriterJobClosure
        {
            Format = "nexus.writer.job-closure", Version = 1, InstanceId = value.InstanceId.ToString("D"),
            OperationId = value.OperationId.ToString("D"), WriterId = value.WriterId.ToString("D"), JobName = value.JobName, SessionId = value.SessionId,
            JournalIds = value.JournalIds.Select(id => id.ToString("D")).ToArray(), Creator = ToWire(value.Creator),
            Root = value.Root is null ? null : ToWire(value.Root), Family = value.Family.Select(ToWire).ToArray(),
            TotalProcesses = value.Family.Length, ActiveProcesses = 0, Disposition = value.WasExecuted ? "stopped" : "notExecuted",
            ClosedAt = value.ClosedAt.UtcDateTime.ToString("O", CultureInfo.InvariantCulture), RunElapsedMilliseconds = value.RunElapsedMilliseconds
        };
        var bytes = BoundedJson.Serialize(wire, null);
        _ = Decode(bytes);
        var digest = Convert.ToHexStringLower(SHA256.HashData(bytes));
        return (new($"blobs/plans/{digest}.json", bytes.LongLength, digest), bytes);
    }

    internal FrozenJobClosure Read(BlobReference reference, byte[] bytes)
    {
        if (reference.RelativePath != $"blobs/plans/{reference.Sha256}.json" || reference.SizeBytes is < 1 or > StrictJson.MaximumBytes ||
            reference.SizeBytes != bytes.LongLength || reference.Sha256 != Convert.ToHexStringLower(SHA256.HashData(bytes)))
            throw new IOException("writer_job_closure_reference_invalid");
        return Decode(bytes);
    }

    private FrozenJobClosure Decode(ReadOnlyMemory<byte> bytes)
    {
        var wire = StrictJson.ReadFrozen<WriterJobClosure>(bytes);
        if (wire.Format != "nexus.writer.job-closure" || wire.Version != 1 || wire.ActiveProcesses != 0 ||
            wire.SessionId is < 0 or > int.MaxValue || wire.Disposition is not ("stopped" or "notExecuted") ||
            wire.JournalIds.Count is < 1 or > 32 || wire.Family.Count > 4096 ||
            wire.JobName is not { Length: 50 } || !wire.JobName.StartsWith("Local\\NexusWorker-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(wire.JobName[18..], "N", out _))
            throw new IOException("writer_job_closure_unrecognized");
        var result = new FrozenJobClosure(Guid.Parse(wire.InstanceId), Guid.Parse(wire.OperationId), Guid.Parse(wire.WriterId), FromWire(wire.Creator, false),
            wire.JobName, checked((int)wire.SessionId), wire.JournalIds.Select(Guid.Parse).ToImmutableArray(),
            wire.Root is null ? null : FromWire(wire.Root, allowKernel: true), wire.Family.Select(member => FromWire(member, allowKernel: true)).ToImmutableArray(), wire.Disposition == "stopped",
            DateTimeOffset.Parse(wire.ClosedAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind))
            { RunElapsedMilliseconds = wire.RunElapsedMilliseconds };
        if (result.InstanceId != instance.InstanceId || result.OperationId == Guid.Empty || result.WriterId == Guid.Empty ||
            result.JournalIds.Any(id => id == Guid.Empty) || result.JournalIds.Distinct().Count() != result.JournalIds.Length ||
            wire.TotalProcesses != result.Family.Length || result.Family.DistinctBy(member => (member.ProcessId, member.CreatedAtUtc)).Count() != result.Family.Length ||
            result.Family.Contains(result.Creator) || result.Family.IsEmpty != (result.Root is null) ||
            result.Root is not null && !result.Family.Contains(result.Root) || result.WasExecuted && result.Root is null ||
            !result.WasExecuted && (result.Family.Length > 1 || result.RunElapsedMilliseconds is > 0) ||
            result.RunElapsedMilliseconds is < 0 or > 922337203685477)
            throw new IOException("writer_job_closure_unrecognized");
        return result;
    }

    private static WriterJobClosureProcess ToWire(ProcessIdentity value) => new()
    {
        ProcessId = value.ProcessId, CreatedAtUtc = value.CreatedAtUtc.ToString("O", CultureInfo.InvariantCulture), ImagePath = value.ImagePath,
        ImageSha256 = value.ImageSha256.Length == 0 ? null : value.ImageSha256,
        UserSid = value.UserSid.Length == 0 ? null : value.UserSid,
        Elevated = value.ImageSha256.Length == 0 ? null : value.IsElevated
    };
    private static ProcessIdentity FromWire(WriterJobClosureProcess value, bool allowKernel)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (value.ProcessId is < 1 or > int.MaxValue || value.ImagePath.Length is < 4 or > 32767)
            throw new IOException("writer_job_process_identity_invalid");
        var created = DateTime.Parse(value.CreatedAtUtc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        if (created.Kind != DateTimeKind.Utc || PhysicalPathPolicy.NormalizeSyntax(value.ImagePath) != value.ImagePath)
            throw new IOException("writer_job_process_identity_invalid");
        if (allowKernel && value.ImageSha256 is null && value.UserSid is null && value.Elevated is null)
            return new(checked((int)value.ProcessId), created, value.ImagePath, string.Empty, string.Empty, false);
        if (value.ImageSha256 is not { Length: 64 } || value.ImageSha256.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            value.UserSid is not { Length: >= 3 and <= 256 } || value.Elevated is null ||
            new SecurityIdentifier(value.UserSid).Value != value.UserSid)
            throw new IOException("writer_job_process_identity_invalid");
        return new(checked((int)value.ProcessId), created, value.ImagePath, value.ImageSha256, value.UserSid, value.Elevated.Value);
    }
}
