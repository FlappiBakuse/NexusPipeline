using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Configuration;

namespace NexusPipeline.Platform.Configuration;

internal static class IniConfigurationSpans
{
    internal static ConfigurationSpanNode Parse(byte[] bytes, int offset)
    {
        var top = new Section(offset);
        var current = top;
        var sections = new List<(string Name, Section Section)>();
        var entries = 0;
        for (var start = offset; start < bytes.Length;)
        {
            var newline = Array.IndexOf(bytes, (byte)'\n', start);
            var end = newline < 0 ? bytes.Length : newline;
            var lineOffset = start;
            var lineStart = lineOffset;
            start = newline < 0 ? bytes.Length : newline + 1;
            var line = Trim(bytes.AsSpan(lineStart, end - lineStart), ref lineStart);
            if (line.IsEmpty || line[0] is (byte)';' or (byte)'#') continue;
            if (++entries > 8192 || line.Contains((byte)'\0') || line.Contains((byte)'\r')) throw Invalid();
            if (line[0] == '[')
            {
                if (line[^1] != ']') throw Invalid();
                current.End = lineOffset;
                var name = Name(Encoding.UTF8.GetString(line[1..^1]).Trim());
                current = new(start);
                sections.Add((name, current));
                continue;
            }
            var separator = line.IndexOf((byte)'=');
            if (separator < 1) throw Invalid();
            var key = Name(Encoding.UTF8.GetString(line[..separator]).Trim());
            var valueStart = lineStart + separator + 1;
            var value = Trim(line[(separator + 1)..], ref valueStart);
            current.Add(key, new(valueStart, valueStart + value.Length,
                JsonValue.Create(Encoding.UTF8.GetString(value)), null, null));
        }
        current.End = bytes.Length;
        foreach (var (name, section) in sections) top.Add(name, section.Node());
        return top.Node();
    }

    internal static byte[] EncodeValue(JsonElement value)
    {
        var text = value.ValueKind == JsonValueKind.String ? value.GetString()! : throw Invalid();
        if (text.AsSpan().ContainsAny('\r', '\n', '\0') || text != text.Trim(' ', '\t')) throw Invalid();
        return Encoding.UTF8.GetBytes(text);
    }

    internal static (int Offset, byte[] Bytes) Insert(byte[] source, int offset, string name, JsonElement value)
    {
        var newline = source.AsSpan().IndexOf("\r\n"u8) < 0 ? "\n" : "\r\n";
        var bom = offset == 3 && source.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf });
        var prefix = offset == 0 || bom || source[offset - 1] == '\n' ? "" : newline;
        return (offset, Encoding.UTF8.GetBytes(prefix + Name(name) + "=")
            .Concat(EncodeValue(value)).Concat(Encoding.UTF8.GetBytes(newline)).ToArray());
    }

    private static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> value, ref int start)
    {
        while (!value.IsEmpty && value[0] is (byte)' ' or (byte)'\t') { start++; value = value[1..]; }
        if (!value.IsEmpty && value[^1] == '\r') value = value[..^1];
        while (!value.IsEmpty && value[^1] is (byte)' ' or (byte)'\t') value = value[..^1];
        return value;
    }

    private static string Name(string name)
    {
        if (name.Length == 0 || name != name.Trim() || name[0] is ';' or '#' || name.IndexOfAny(['[', ']', '=']) >= 0 || name.Any(char.IsControl))
            throw Invalid();
        return name;
    }

    private static ConfigurationException Invalid() => new("configuration_document_invalid");

    private sealed class Section(int start)
    {
        private readonly Dictionary<string, ConfigurationSpanNode> _properties = new(StringComparer.Ordinal);
        internal int End { get; set; }

        internal void Add(string name, ConfigurationSpanNode value)
        {
            if (!_properties.TryAdd(name, value)) throw Invalid();
        }

        internal ConfigurationSpanNode Node() => new(start, End,
            new JsonObject(_properties.Select(item => KeyValuePair.Create(item.Key, item.Value.Value?.DeepClone()))), _properties, null);
    }
}
