using System.Buffers;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Host.Control.Http;

internal static class ControlRequestBody
{
    internal const int MaximumBytes = StrictJson.MaximumBytes;
    internal static async Task<ControlJsonBody> ReadAsync(HttpContext context, int maximum)
    {
        RequireJson(context, maximum);
        using var body = await ReadBytesAsync(context.Request, maximum, context.RequestAborted);
        var owned = body.Content.ToArray();
        try { return new(StrictJson.Parse(owned), owned); }
        catch { CryptographicOperations.ZeroMemory(owned); throw; }
    }

    internal static async Task<T> ReadAsync<T>(HttpContext context, int maximum, JsonTypeInfo<T> type) where T : class
    {
        RequireJson(context, maximum);
        using var body = await ReadBytesAsync(context.Request, maximum, context.RequestAborted);
        return ControlRequestJson.Read(body.Content.Span, type);
    }

    private static void RequireJson(HttpContext context, int maximum)
    {
        if (maximum is < 1 or > MaximumBytes) throw new ArgumentOutOfRangeException(nameof(maximum));
        if (context.Request.Headers.ContentEncoding.Count != 0) throw new ControlRequestException(415, "request_encoding_unsupported");
        if (!MediaTypeHeaderValue.TryParse(context.Request.ContentType, out var content) ||
            !string.Equals(content.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            content.Parameters.Count > 1 || content.Parameters.Any(value => !value.Name.Equals("charset", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(value.Value?.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase)))
            throw new ControlRequestException(415, "request_media_type_invalid");
    }

    internal static async Task<PooledControlBody> ReadBytesAsync(HttpRequest request, int maximum, CancellationToken cancellationToken)
    {
        if (request.ContentLength > maximum) throw new ControlRequestException(413, "request_too_large");
        var initial = request.ContentLength is { } length && length >= 0 ? (int)length + 1 : 8192;
        var bytes = ArrayPool<byte>.Shared.Rent(Math.Min(maximum, initial));
        var count = 0;
        try
        {
            while (count < maximum)
            {
                if (count == bytes.Length)
                {
                    var expanded = ArrayPool<byte>.Shared.Rent(Math.Min(maximum, bytes.Length * 2));
                    bytes.AsSpan(0, count).CopyTo(expanded);
                    PooledControlBody.Return(bytes);
                    bytes = expanded;
                }
                var read = await request.Body.ReadAsync(bytes.AsMemory(count,
                    Math.Min(bytes.Length - count, maximum - count)), cancellationToken);
                if (read == 0) break;
                count += read;
            }
            if (count == maximum)
            {
                var extra = new byte[1];
                try
                {
                    if (await request.Body.ReadAsync(extra.AsMemory(), cancellationToken) != 0)
                        throw new ControlRequestException(413, "request_too_large");
                }
                finally { CryptographicOperations.ZeroMemory(extra); }
            }
            return new(bytes, count);
        }
        catch { PooledControlBody.Return(bytes); throw; }
    }

    internal static void RequireMembers(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object ||
            value.EnumerateObject().Any(member => !names.Contains(member.Name, StringComparer.Ordinal)))
            throw new ControlRequestException(400, "request_shape_invalid");
    }

    internal static Guid Uuid(JsonElement value) =>
        value.ValueKind == JsonValueKind.String ? Uuid(value.GetString()) :
            throw new ControlRequestException(400, "request_identity_invalid");

    internal static Guid Uuid(string? value) => ControlRequestJson.CanonicalUuid(value, out var id) ? id :
        throw new ControlRequestException(400, "request_identity_invalid");
}

internal sealed class ControlJsonBody(JsonDocument document, byte[] owned) : IDisposable
{
    internal JsonElement Root => document.RootElement;
    public void Dispose()
    {
        document.Dispose();
        CryptographicOperations.ZeroMemory(owned);
    }
}

internal sealed class PooledControlBody(byte[] bytes, int count) : IDisposable
{
    private byte[]? _bytes = bytes;
    internal ReadOnlyMemory<byte> Content => (_bytes ?? throw new ObjectDisposedException(nameof(PooledControlBody))).AsMemory(0, count);
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _bytes, null) is { } previous) Return(previous);
    }

    internal static void Return(byte[] bytes)
    {
        CryptographicOperations.ZeroMemory(bytes);
        ArrayPool<byte>.Shared.Return(bytes);
    }
}

internal sealed class ControlRequestException(int status, string code) : Exception(code)
{
    internal int Status { get; } = status;
}
