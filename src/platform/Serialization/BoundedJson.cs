using System.Text.Json;

namespace NexusPipeline.Platform.Serialization;

public static class BoundedJson
{
    public static byte[] Serialize<T>(T value, JsonSerializerOptions? options = null)
        => Serialize(value, options, StrictJson.MaximumBytes);

    internal static byte[] Serialize<T>(T value, JsonSerializerOptions? options, int maximumBytes)
    {
        if (maximumBytes is < 1 or > 32 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        using var output = new LimitedOutput(maximumBytes);
        JsonSerializer.Serialize(output, value, options);
        return output.ToArray();
    }

    internal static void RequireSize<T>(T value)
    {
        using var output = new LimitedOutput(StrictJson.MaximumBytes, storeBytes: false);
        JsonSerializer.Serialize(output, value);
    }

    private sealed class LimitedOutput(int maximumBytes, bool storeBytes = true) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            Require(count);
            if (storeBytes) base.Write(buffer, offset, count);
            else Position += count;
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Require(buffer.Length);
            if (storeBytes) base.Write(buffer);
            else Position += buffer.Length;
        }

        public override void WriteByte(byte value)
        {
            Require(1);
            if (storeBytes) base.WriteByte(value);
            else Position++;
        }

        private void Require(int count)
        {
            if (count > maximumBytes - Position) throw new JsonException("invalid_json_size");
        }
    }
}
