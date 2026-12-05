using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Platform.Storage;

internal sealed record RuntimeConfigDiagnostic(string FileName, long Line, string Code, string? Member);
internal static class RuntimeDocumentFile
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        IndentSize = 2,
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All),
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    internal static byte[] Encode<T>(T value) => [.. JsonSerializer.SerializeToUtf8Bytes(value, Json), (byte)'\n'];

    internal static void Replace(string path, byte[] bytes) => Replace(path, bytes, durable: false);

    internal static void Replace(string path, byte[] bytes, bool durable)
    {
        var staging = PhysicalPathPolicy.NormalizeWithoutLinks(path + ".tmp");
        Stage(staging, bytes, durable);
        File.Move(staging, PhysicalPathPolicy.NormalizeWithoutLinks(path), overwrite: true);
    }

    internal static void Stage(string path, byte[] bytes, bool durable)
    {
        if (File.Exists(path)) File.Delete(path);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(bytes);
        // lint-allow: PERF_NO_WRITETHROUGH_OR_FSYNC - cross-file config publication and recovery markers must be durable before moving originals or committing SQLite
        if (durable) output.Flush(flushToDisk: true);
    }
}

internal static class StoredPlanFormat
{
    internal static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    internal static bool IsReference(BlobReference? reference) =>
        reference is not null && reference.Sha256 is { Length: 64 } &&
        reference.Sha256.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') &&
        reference.SizeBytes is >= 1 and <= StrictJson.MaximumBytes && reference.RelativePath == $"blobs/plans/{reference.Sha256}.json";
}
