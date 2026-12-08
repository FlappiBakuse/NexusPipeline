using NexusPipeline.Core.Configuration;
using System.Globalization;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text;
using YamlDotNet.Core.Events;
using YamlDotNet.Core;

namespace NexusPipeline.Platform.Configuration;

internal sealed class ConfigurationSpanNode(int start, int end, JsonNode? value,
    Dictionary<string, ConfigurationSpanNode>? properties, List<ConfigurationSpanNode>? items)
{
    internal int Start { get; } = start;
    internal int End { get; } = end;
    internal JsonNode? Value { get; } = value;
    internal Dictionary<string, ConfigurationSpanNode>? Properties { get; } = properties;
    internal List<ConfigurationSpanNode>? Items { get; } = items;

    internal ResolvedConfigurationNode Resolve(ConfigurationSelector selector)
    {
        var current = this;
        var path = new List<object>();
        foreach (var step in selector.Steps)
        {
            if (step is ConfigurationProperty property && current.Properties is { } properties && properties.TryGetValue(property.Name, out var child))
            { current = child; path.Add(property.Name); }
            else if (step is ConfigurationIndex index && current.Items is { } items && index.Index < items.Count)
            { current = items[index.Index]; path.Add(index.Index); }
            else if (step is ConfigurationMatch match && current.Items is { } matches)
            {
                var selected = matches.Select((node, index) => (node, index)).Where(pair =>
                    pair.node.Properties?.TryGetValue(match.Property, out var id) == true &&
                    id.Value is JsonValue scalar && scalar.TryGetValue<string>(out var text) && text == match.Value).ToArray();
                if (selected.Length != 1) throw new ConfigurationException(selected.Length == 0
                    ? "configuration_selector_not_found" : "configuration_selector_ambiguous");
                current = selected[0].node; path.Add(selected[0].index);
            }
            else throw new ConfigurationException("configuration_selector_not_found");
        }
        return new(current, path.AsReadOnly());
    }

    internal ResolvedConfigurationNode Missing(ConfigurationSelector selector)
    {
        if (selector.Steps.LastOrDefault() is not ConfigurationProperty property)
            throw new ConfigurationException("configuration_patch_absence_invalid");
        var parent = Resolve(new(selector.Steps.RemoveAt(selector.Steps.Length - 1)));
        if (parent.Node.Properties is not { } properties) throw new ConfigurationException("configuration_selector_not_found");
        if (properties.ContainsKey(property.Name)) throw new ConfigurationException("configuration_patch_expected_mismatch");
        return new(parent.Node, parent.Path.Append<object>(property.Name).ToArray());
    }
}

internal sealed record ResolvedConfigurationNode(ConfigurationSpanNode Node, IReadOnlyList<object> Path);

internal static class ConfigurationSpanAccess
{
    internal static void Require(ConfigurationSpanNode root, ConfigurationSelector selector, ResolvedConfigurationNode target,
        IReadOnlyList<ConfigurationAccessGrant> grants, IReadOnlyList<ConfigurationSelector> protectedSelectors)
    {
        var allowed = false;
        foreach (var grant in grants)
        {
            try
            {
                var path = ResolveGrant(root, grant.Selector);
                allowed |= Prefix(path, target.Path) && (grant.Descendants || path.Count == target.Path.Count);
            }
            catch (ConfigurationException error) when (error.Message == "configuration_selector_not_found") { }
        }
        if (!allowed) throw new ConfigurationException("configuration_access_denied");
        foreach (var denied in protectedSelectors)
        {
            try
            {
                var path = root.Resolve(denied).Path;
                if (Prefix(path, target.Path) || Prefix(target.Path, path)) throw new ConfigurationException("configuration_access_denied");
            }
            catch (ConfigurationException error) when (error.Message == "configuration_selector_not_found")
            {
                if (MayOverlap(denied, selector)) throw new ConfigurationException("configuration_access_denied");
            }
        }
    }

    private static IReadOnlyList<object> ResolveGrant(ConfigurationSpanNode root, ConfigurationSelector selector)
    {
        try { return root.Resolve(selector).Path; }
        catch (ConfigurationException error) when (error.Message == "configuration_selector_not_found")
        { return root.Missing(selector).Path; }
    }

    internal static bool Prefix(IReadOnlyList<object> parent, IReadOnlyList<object> child)
    {
        if (parent.Count > child.Count) return false;
        for (var index = 0; index < parent.Count; index++)
            if (!Equals(parent[index], child[index])) return false;
        return true;
    }

    private static bool MayOverlap(ConfigurationSelector left, ConfigurationSelector right)
    {
        for (var index = 0; index < Math.Min(left.Steps.Length, right.Steps.Length); index++)
        {
            var a = left.Steps[index]; var b = right.Steps[index];
            if (a is ConfigurationProperty pa && b is ConfigurationProperty pb && pa.Name != pb.Name ||
                a is ConfigurationIndex ia && b is ConfigurationIndex ib && ia.Index != ib.Index ||
                a is ConfigurationMatch ma && b is ConfigurationMatch mb && ma.Property == mb.Property && ma.Value != mb.Value)
                return false;
            if ((a is ConfigurationProperty) != (b is ConfigurationProperty)) return false;
        }
        return true;
    }
}

internal static class JsonConfigurationSpans
{
    internal static ConfigurationSpanNode Parse(ReadOnlySpan<byte> source, int offset, bool comments)
    {
        var reader = new Utf8JsonReader(source[offset..], new JsonReaderOptions
            { MaxDepth = 32, AllowTrailingCommas = comments, CommentHandling = comments ? JsonCommentHandling.Skip : JsonCommentHandling.Disallow });
        if (!reader.Read()) throw new ConfigurationException("configuration_document_empty");
        var count = 0;
        var root = Read(ref reader, offset, ref count);
        if (reader.Read()) throw new ConfigurationException("configuration_document_invalid");
        return root;
    }

    private static ConfigurationSpanNode Read(ref Utf8JsonReader reader, int offset, ref int count)
    {
        if (++count > 8192) throw new ConfigurationException("configuration_document_node_limit");
        var start = checked(offset + (int)reader.TokenStartIndex);
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            var properties = new Dictionary<string, ConfigurationSpanNode>(StringComparer.Ordinal);
            var value = new JsonObject();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName) throw new ConfigurationException("configuration_document_invalid");
                if (reader.ValueSpan.Length > 262144) throw new ConfigurationException("configuration_scalar_limit");
                var name = reader.GetString()!;
                if (!reader.Read()) throw new ConfigurationException("configuration_document_invalid");
                var node = Read(ref reader, offset, ref count);
                if (!properties.TryAdd(name, node)) throw new ConfigurationException("configuration_document_duplicate_key");
                value.Add(name, node.Value);
            }
            if (reader.TokenType != JsonTokenType.EndObject) throw new ConfigurationException("configuration_document_invalid");
            return new(start, checked(offset + (int)reader.BytesConsumed), value, properties, null);
        }
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            var items = new List<ConfigurationSpanNode>();
            var value = new JsonArray();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                var node = Read(ref reader, offset, ref count);
                items.Add(node); value.Add(node.Value);
            }
            if (reader.TokenType != JsonTokenType.EndArray) throw new ConfigurationException("configuration_document_invalid");
            return new(start, checked(offset + (int)reader.BytesConsumed), value, items: items, properties: null);
        }
        JsonNode? scalar = reader.TokenType switch
        {
            JsonTokenType.String => JsonValue.Create(reader.GetString()),
            JsonTokenType.True => JsonValue.Create(true), JsonTokenType.False => JsonValue.Create(false),
            JsonTokenType.Null => null, JsonTokenType.Number => Number(ref reader),
            _ => throw new ConfigurationException("configuration_document_invalid")
        };
        if (reader.HasValueSequence || reader.ValueSpan.Length > 262144) throw new ConfigurationException("configuration_scalar_limit");
        return new(start, checked(offset + (int)reader.BytesConsumed), scalar, null, null);
    }

    private static JsonNode Number(ref Utf8JsonReader reader)
    {
        if (!reader.TryGetDouble(out var number) || !double.IsFinite(number)) throw new ConfigurationException("configuration_number_invalid");
        using var value = JsonDocument.ParseValue(ref reader);
        return JsonValue.Create(value.RootElement.Clone())!;
    }
}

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

internal sealed class YamlConfigurationSpans(ConfigurationUtf8Offsets source)
{
    private int _nodes;

    internal ConfigurationSpanNode Parse()
    {
        var parser = new Parser(new StringReader(source.Text));
        parser.Consume<StreamStart>();
        parser.Consume<DocumentStart>();
        var result = Read(parser, 0);
        parser.Consume<DocumentEnd>();
        parser.Consume<StreamEnd>();
        return result;
    }

    private ConfigurationSpanNode Read(IParser parser, int depth)
    {
        if (++_nodes > 8192 || depth > 32) throw new ConfigurationException("configuration_document_node_limit");
        var current = parser.Current ?? throw new ConfigurationException("configuration_document_empty");
        if (current is AnchorAlias || current is NodeEvent node && (!node.Anchor.IsEmpty || !node.Tag.IsEmpty))
            throw new ConfigurationException("configuration_yaml_reference_unsupported");
        if (current is Scalar scalar)
        {
            parser.MoveNext();
            var end = scalar.Style is ScalarStyle.Literal or ScalarStyle.Folded
                ? source.TrimBlockEnd(scalar.Start.Index, scalar.End.Index) : source.Byte(scalar.End.Index);
            return new(source.Byte(scalar.Start.Index), end, YamlConfigurationScalars.Read(scalar), null, null);
        }
        if (current is MappingStart mapping) return Mapping(parser, mapping, depth);
        if (current is SequenceStart sequence) return Sequence(parser, sequence, depth);
        throw new ConfigurationException("configuration_document_invalid");
    }

    private ConfigurationSpanNode Mapping(IParser parser, MappingStart start, int depth)
    {
        parser.MoveNext();
        var properties = new Dictionary<string, ConfigurationSpanNode>(StringComparer.Ordinal);
        var value = new JsonObject();
        var end = source.Byte(start.Start.Index);
        while (parser.Current is not MappingEnd)
        {
            if (parser.Current is not Scalar key || key.Value == "<<" || !key.Anchor.IsEmpty || !key.Tag.IsEmpty)
                throw new ConfigurationException("configuration_yaml_key_unsupported");
            if (System.Text.Encoding.UTF8.GetByteCount(key.Value) > 262144) throw new ConfigurationException("configuration_scalar_limit");
            parser.MoveNext();
            var child = Read(parser, depth + 1);
            if (!properties.TryAdd(key.Value, child)) throw new ConfigurationException("configuration_document_duplicate_key");
            value.Add(key.Value, child.Value);
            end = Math.Max(source.Byte(key.End.Index), child.End);
        }
        var finish = parser.Consume<MappingEnd>();
        if (start.Style == MappingStyle.Flow) end = source.FlowEnd(finish.End.Index, '}');
        return new(source.Byte(start.Start.Index), end, value, properties, null);
    }

    private ConfigurationSpanNode Sequence(IParser parser, SequenceStart start, int depth)
    {
        parser.MoveNext();
        var items = new List<ConfigurationSpanNode>();
        var value = new JsonArray();
        var end = source.Byte(start.Start.Index);
        while (parser.Current is not SequenceEnd)
        {
            var child = Read(parser, depth + 1);
            items.Add(child); value.Add(child.Value); end = child.End;
        }
        var finish = parser.Consume<SequenceEnd>();
        if (start.Style == SequenceStyle.Flow) end = source.FlowEnd(finish.End.Index, ']');
        return new(source.Byte(start.Start.Index), end, value, items: items, properties: null);
    }
}

internal static class YamlConfigurationScalars
{
    private static readonly Regex Integer = new("^[+-]?[0-9]+$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Floating = new("^[+-]?(?:[0-9]+(?:\\.[0-9]*)?|\\.[0-9]+)(?:[eE][+-]?[0-9]+)?$", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static JsonNode? Read(Scalar scalar)
    {
        if (Encoding.UTF8.GetByteCount(scalar.Value) > 262144) throw new ConfigurationException("configuration_scalar_limit");
        var text = scalar.Value;
        if (scalar.Style != ScalarStyle.Plain) return JsonValue.Create(text);
        if (text is "" or "~" or "null" or "Null" or "NULL") return null;
        if (text is "true" or "True" or "TRUE") return JsonValue.Create(true);
        if (text is "false" or "False" or "FALSE") return JsonValue.Create(false);
        if (text.ToLowerInvariant() is ".nan" or ".inf" or "+.inf" or "-.inf") throw new ConfigurationException("configuration_number_invalid");
        if (text.StartsWith("0x", StringComparison.Ordinal) && text.Length > 2 && text[2..].All(Uri.IsHexDigit))
        {
            if (text.Length > 512) throw new ConfigurationException("configuration_number_invalid");
            return Number(BigInteger.Parse("0" + text[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
        }
        if (text.StartsWith("0o", StringComparison.Ordinal) && text.Length > 2 && text[2..].All(character => character is >= '0' and <= '7'))
        {
            if (text.Length > 512) throw new ConfigurationException("configuration_number_invalid");
            var value = BigInteger.Zero;
            foreach (var character in text[2..]) value = value * 8 + (character - '0');
            return Number(value.ToString(CultureInfo.InvariantCulture));
        }
        if (Integer.IsMatch(text))
        {
            if (text.Length > 512) throw new ConfigurationException("configuration_number_invalid");
            return Number(BigInteger.Parse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture));
        }
        if (!Floating.IsMatch(text)) return JsonValue.Create(text);
        if (text.Length > 512) throw new ConfigurationException("configuration_number_invalid");
        var parts = text.TrimStart('+').Split(['e', 'E'], 2);
        var mantissa = parts[0];
        if (mantissa.StartsWith('.')) mantissa = "0" + mantissa;
        if (mantissa.StartsWith("-.", StringComparison.Ordinal)) mantissa = "-0" + mantissa[1..];
        if (mantissa.EndsWith('.')) mantissa += "0";
        var sign = mantissa.StartsWith('-') ? "-" : "";
        var digits = mantissa.TrimStart('-').TrimStart('0');
        if (digits.Length == 0 || digits.StartsWith('.')) digits = "0" + digits;
        return Number(sign + digits + (parts.Length == 2 ? "e" + parts[1] : ""));
    }

    private static JsonNode Number(string text)
    {
        using var document = JsonDocument.Parse(text);
        if (!document.RootElement.TryGetDouble(out var value) || !double.IsFinite(value)) throw new ConfigurationException("configuration_number_invalid");
        return JsonValue.Create(document.RootElement.Clone())!;
    }
}

internal sealed class ConfigurationUtf8Offsets
{
    internal string Text { get; }
    private readonly int[] _offsets;

    internal ConfigurationUtf8Offsets(ReadOnlySpan<byte> bytes, int offset)
    {
        Text = new UTF8Encoding(false, true).GetString(bytes[offset..]);
        _offsets = new int[Text.Length + 1];
        var total = offset;
        for (var index = 0; index < Text.Length; index++)
        {
            _offsets[index] = total;
            var width = char.IsHighSurrogate(Text[index]) ? 2 : 1;
            total += Encoding.UTF8.GetByteCount(Text.AsSpan(index, width));
            if (width == 2) _offsets[++index] = -1;
        }
        _offsets[^1] = total;
    }

    internal int Byte(long character)
    {
        if (character < 0 || character >= _offsets.Length || _offsets[(int)character] < 0)
            throw new ConfigurationException("configuration_span_invalid");
        return _offsets[(int)character];
    }

    internal int TrimBlockEnd(long start, long end)
    {
        var result = checked((int)end);
        while (result > start && Text[result - 1] is ' ' or '\t' or '\r' or '\n') result--;
        return Byte(result);
    }

    internal int FlowEnd(long character, char closing)
    {
        // YamlDotNet's flow end event points at the closing delimiter, excluding that character.
        if (character < 0 || character >= Text.Length || Text[(int)character] != closing)
            throw new ConfigurationException("configuration_span_invalid");
        return Byte(character + 1);
    }
}
