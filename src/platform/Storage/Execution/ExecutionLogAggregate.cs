using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Records;

namespace NexusPipeline.Platform.Storage.Execution;

internal sealed record RunLogSnapshot(string RelativePath, long SizeBytes, string Sha256);
internal sealed record ExecutionLogContent(RunLogSnapshot Reference, long ObservedBytes, long DiscardedBytes,
    bool IsComplete, ImmutableArray<RawOutputPart> Parts, IReadOnlyList<RawOutputReference> Invocations);

internal static class ExecutionLogAggregation
{
    internal static ExecutionLogContent Create(RunLogKey key,
        IReadOnlyList<(int Ordinal, RawOutputReference Reference, RawOutputManifest Raw)> sources)
    {
        if (sources.Count is < 1 or > 99) throw Invalid();
        var invocations = sources.Select(source => source.Reference).ToArray();
        var first = invocations[0];
        if (invocations.Any(reference => reference.RelativePath != first.RelativePath)) throw Invalid();
        var metadata = JsonSerializer.SerializeToUtf8Bytes(invocations);
        var snapshot = new RunLogSnapshot(first.RelativePath, metadata.LongLength, Convert.ToHexStringLower(SHA256.HashData(metadata)));
        long observed = 0, discarded = 0;
        var parts = ImmutableArray.CreateBuilder<RawOutputPart>();
        foreach (var source in sources)
        {
            if (source.Raw.Binding.RunId != key.RunId || source.Raw.Binding.AttemptId != key.AttemptId ||
                source.Raw.Binding.StepId != key.StepId) throw Invalid();
            parts.AddRange(source.Raw.Parts.Select(part => part with { Offset = checked(part.Offset + observed) }));
            observed = checked(observed + source.Raw.ObservedBytes);
            discarded = checked(discarded + source.Raw.DiscardedBytes);
        }
        if (parts.Count > RawOutputCodec.MaximumParts || observed - discarded > RawOutputCodec.MaximumRecordedBytes)
            throw Invalid();
        return new(snapshot, observed, discarded, sources.All(source => source.Raw.IsComplete), parts.ToImmutable(), invocations);
    }

    internal static string PartId(RunLogSnapshot snapshot, int index)
        => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(FormattableString.Invariant($"{snapshot.Sha256}:{index}"))));

    private static IOException Invalid() => new("record_log_invocations_unbound");
}
