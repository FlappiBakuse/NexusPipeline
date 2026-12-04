using System.Globalization;
using System.Text;
using System.Text.Json;
using NexusPipeline.Platform.Processes;

namespace NexusPipeline.Platform.Storage.Execution;

internal sealed record RawOutputReference(string RelativePath, Guid SegmentId,
    long LogStart, long LogEnd, long MetadataStart, long MetadataEnd, long ObservedBytes,
    long? StandardOutputEofOffset, long? StandardOutputEndOrder, long? StandardErrorEofOffset, long? StandardErrorEndOrder,
    bool IsFinal, bool FilesComplete, string? FailureCode, FileLogBaselineReference? FileLogBaseline);

internal sealed record RunLogBoundary(long Offset, string Kind, long Observed = 0,
    ProcessOutputSource? Source = null, int? Epoch = null, long? FileOffset = null,
    FileLogEpoch? File = null, StepEvidenceBinding? Binding = null, Guid? Segment = null, string? Completeness = null);

internal sealed record RunLogSliceFile(string RelativePath, long Offset, long SizeBytes);

internal static class RunLogFile
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.CamelCase, false) }
    };

    internal static void Append(FileStream stream, RunLogBoundary boundary)
    {
        JsonSerializer.Serialize(stream, boundary, Json);
        stream.WriteByte((byte)'\n');
    }

    internal static string PathFor(RuntimeInstance instance, string relative)
    {
        var parts = relative.Split('/');
        if (parts is not ["data", "logs", "runs", var date, var folder, var file] ||
            !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            !RuntimeFileNames.IsLeaf(folder) || !RuntimeFileNames.IsLeaf(file) || !file.EndsWith(".log", StringComparison.Ordinal))
            throw Invalid();
        return PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(new RuntimeLayout(instance).RunLogs, date, folder, file));
    }

    internal static FileStream Open(RuntimeInstance instance, string relative) => new(PathFor(instance, relative),
        FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);

    internal static FileStream OpenMetadata(RuntimeInstance instance, string relative) => new(MetadataPath(PathFor(instance, relative)),
        FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536);

    internal static string MetadataPath(string log) => Path.ChangeExtension(log, ".meta.jsonl");

    internal static void RequireAvailable(RuntimeInstance instance, RawOutputReference reference)
    {
        using var input = Open(instance, reference.RelativePath);
        if (reference.LogEnd > input.Length) throw Invalid();
    }

    internal static byte[] Read(RuntimeInstance instance, RunLogSliceFile slice, int? tailBytes = null)
    {
        using var input = Open(instance, slice.RelativePath);
        return Read(input, slice, tailBytes);
    }

    internal static byte[] Read(FileStream input, RunLogSliceFile slice, int? tailBytes = null)
    {
        var count = (int)Math.Min(slice.SizeBytes, tailBytes ?? 65536);
        input.Position = checked(slice.Offset + slice.SizeBytes - count);
        var bytes = new byte[count];
        input.ReadExactly(bytes);
        return bytes;
    }

    internal static IEnumerable<RunLogBoundary> ReadMetadata(RuntimeInstance instance, RawOutputReference reference)
    {
        using var input = OpenMetadata(instance, reference.RelativePath);
        if (reference.MetadataStart < 0 || reference.MetadataEnd <= reference.MetadataStart ||
            reference.MetadataEnd > input.Length || reference.MetadataEnd - reference.MetadataStart > 4 * 1024 * 1024)
            throw Invalid();
        input.Position = reference.MetadataStart;
        var bytes = new byte[(int)(reference.MetadataEnd - reference.MetadataStart)];
        input.ReadExactly(bytes);
        if (bytes[^1] != (byte)'\n') throw Invalid();
        using var lines = new StringReader(new UTF8Encoding(false, true).GetString(bytes));
        while (lines.ReadLine() is { } line)
            yield return JsonSerializer.Deserialize<RunLogBoundary>(line, Json) ?? throw Invalid();
    }

    internal static IOException Invalid() => new("execution_direct_log_unbound");
}
