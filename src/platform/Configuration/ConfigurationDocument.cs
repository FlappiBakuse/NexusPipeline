using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.Core;

namespace NexusPipeline.Platform.Configuration;

public sealed class ConfigurationDocument : IDisposable, IConfigurationValueReader
{
    private readonly object _gate = new();
    private readonly ConfigurationPatchBinding _binding;
    private readonly ConfigurationSyntax _syntax;
    private readonly ConfigurationDocumentAccess _access;
    private byte[]? _source;
    private ConfigurationSpanNode? _root;
    public ConfigurationPatchBinding Binding => _binding;
    public string ResourceId => _binding.ResourceId;
    public long Revision => _binding.Revision;
    public string SourceSha256 => _binding.SourceSha256;
    public bool IsStructured => _syntax != ConfigurationSyntax.Opaque;

    public void Validate()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_source is null, this);
            if (IsStructured) _ = Root();
        }
    }

    public ConfigurationDocument(ConfigurationPatchBinding binding, ConfigurationSyntax syntax, ConfigurationDocumentAccess access,
        ReadOnlyMemory<byte> source)
    {
        ConfigurationPatchPolicy.ValidateBinding(binding);
        if (!Enum.IsDefined(syntax) || source.Length > StrictJson.MaximumBytes) throw new ConfigurationException("configuration_document_limit");
        _binding = binding; _syntax = syntax; _access = ConfigurationPatchPolicy.Freeze(access);
        var bytes = source.ToArray();
        if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != binding.SourceSha256)
        {
            CryptographicOperations.ZeroMemory(bytes);
            throw new ConfigurationException("configuration_source_changed");
        }
        _source = bytes;
    }

    internal static DocumentPatch PreparePatch(Stream source, ConfigurationRevision saved, FileTreeEntry entry,
        long bindingRevision, string subject, ConfigurationSyntax syntax, ConfigurationDocumentAccess access,
        ConfigurationPatchRequest request, string? sourceDigest)
    {
        if (request.Binding.Revision != saved.Revision || request.Binding.ResourceId != saved.Address.ResourceId)
            throw new ConfigurationException("configuration_patch_binding_conflict");
        if (entry.SizeBytes > StrictJson.MaximumBytes || entry.Sha256 != request.Binding.SourceSha256)
            throw new ConfigurationException("configuration_source_changed");
        var bytes = new byte[checked((int)entry.SizeBytes)];
        source.ReadExactly(bytes);
        using var document = new ConfigurationDocument(request.Binding, syntax, access, bytes);
        var candidate = document.Apply(request);
        var digest = Convert.ToHexStringLower(SHA256.HashData(candidate));
        var tree = saved.Tree with { Entries = saved.Tree.Entries.Select(item => item == entry
            ? item with { Sha256 = digest, SizeBytes = candidate.Length } : item).ToArray() };
        var change = new ConfigurationRevisionChange(saved.Address, saved.Revision, bindingRevision, saved.Contract,
            tree, ConfigurationUpdateKind.Repair) { SourceRequestDigest = sourceDigest };
        return new(change, ProfileSnapshotService.Revisions.Identity(request.Binding.OperationId, subject, change), candidate, digest,
            digest != entry.Sha256);
    }

    public JsonElement Read(ConfigurationSelector selector)
    {
        lock (_gate)
        {
            selector = ConfigurationPatchPolicy.Freeze(selector, allowRoot: true);
            ObjectDisposedException.ThrowIf(_source is null, this);
            if (_access.Read.IsEmpty) throw new ConfigurationException("configuration_access_denied");
            var root = Root();
            var selected = root.Resolve(selector);
            ConfigurationSpanAccess.Require(root, selector, selected, _access.Read, _access.Protected);
            return JsonSerializer.SerializeToElement(selected.Node.Value);
        }
    }

    internal void RequireWriteAccess(ConfigurationSelector selector)
    {
        lock (_gate)
        {
            var root = Root();
            ConfigurationSpanAccess.Require(root, selector, root.Resolve(selector), _access.Write, _access.Protected);
        }
    }

    public byte[] Apply(ConfigurationPatchRequest request)
    {
        lock (_gate)
        {
            request = ConfigurationPatchPolicy.Freeze(request);
            if (request.Binding != _binding) throw new ConfigurationException("configuration_patch_binding_conflict");
            ObjectDisposedException.ThrowIf(_source is null, this);
            if (_access.Write.IsEmpty) throw new ConfigurationException("configuration_access_denied");
            var root = Root();
            var edits = new List<BoundEdit>();
            var targets = new List<ResolvedConfigurationNode>();
            foreach (var edit in request.Edits)
            {
                var selected = edit.ExpectedExists ? root.Resolve(edit.Selector) : root.Missing(edit.Selector);
                ConfigurationSpanAccess.Require(root, edit.Selector, selected, _access.Write, _access.Protected);
                if (targets.Any(previous => ConfigurationSpanAccess.Prefix(previous.Path, selected.Path) ||
                    ConfigurationSpanAccess.Prefix(selected.Path, previous.Path)))
                    throw new ConfigurationException("configuration_patch_overlap");
                targets.Add(selected);
                if (edit.ExpectedExists && !JsonNode.DeepEquals(selected.Node.Value, Value(edit.Expected)))
                    throw new ConfigurationException("configuration_patch_expected_mismatch");
                var value = Value(edit.Value);
                if (edit.ExpectedExists && JsonNode.DeepEquals(selected.Node.Value, value)) continue;
                byte[] replacement;
                if (edit.ExpectedExists) replacement = _syntax == ConfigurationSyntax.Ini
                    ? IniConfigurationSpans.EncodeValue(edit.Value) : BoundedJson.Serialize(edit.Value, null);
                else
                {
                    var insertion = ConfigurationPropertyInsertion.Create(_source!, _syntax, selected, edit.Value,
                        edits.Count(previous => previous.Target.Path.Count == selected.Path.Count &&
                            previous.Target.Path.Take(selected.Path.Count - 1).SequenceEqual(selected.Path.Take(selected.Path.Count - 1))));
                    selected = new(new(insertion.Offset, insertion.Offset, null, null, null), selected.Path);
                    replacement = insertion.Bytes;
                }
                edits.Add(new(selected, value, replacement));
            }
            var expected = root.Value?.DeepClone();
            foreach (var edit in edits) Replace(expected, edit.Target.Path, edit.Value);
            var result = Splice(edits);
            try
            {
                var parsed = Parse(result);
                if (!JsonNode.DeepEquals(parsed.Value, expected)) throw new ConfigurationException("configuration_patch_semantics_changed");
                VerifyIdentityPaths(root, parsed, _access.Protected.Concat(request.Edits.Where(edit => edit.ExpectedExists).Select(edit => edit.Selector)));
                foreach (var edit in request.Edits.Where(edit => !edit.ExpectedExists))
                    if (!root.Missing(edit.Selector).Path.SequenceEqual(parsed.Resolve(edit.Selector).Path))
                        throw new ConfigurationException("configuration_selector_identity_changed");
                return result;
            }
            catch { CryptographicOperations.ZeroMemory(result); throw; }
        }
    }

    private ConfigurationSpanNode Root()
    {
        ObjectDisposedException.ThrowIf(_source is null, this);
        if (!IsStructured) throw new ConfigurationException("configuration_resource_opaque");
        return _root ??= Parse(_source);
    }

    private ConfigurationSpanNode Parse(byte[] bytes)
    {
        try
        {
            var offset = bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
            _ = new UTF8Encoding(false, true).GetCharCount(bytes.AsSpan(offset));
            return _syntax switch
            {
                ConfigurationSyntax.Ini => IniConfigurationSpans.Parse(bytes, offset),
                ConfigurationSyntax.Yaml => new YamlConfigurationSpans(new(bytes, offset)).Parse(),
                _ => JsonConfigurationSpans.Parse(bytes, offset, _syntax == ConfigurationSyntax.JsonWithComments)
            };
        }
        catch (Exception error) when (error is YamlException or JsonException or DecoderFallbackException or OverflowException or FormatException or InvalidOperationException)
        { throw new ConfigurationException("configuration_document_invalid"); }
    }

    private byte[] Splice(IReadOnlyList<BoundEdit> edits)
    {
        using var output = new MemoryStream();
        var previous = 0;
        foreach (var edit in edits.OrderBy(edit => edit.Target.Node.Start))
        {
            var node = edit.Target.Node;
            if (node.Start < previous || node.End < node.Start || node.End > _source!.Length)
                throw new ConfigurationException("configuration_span_invalid");
            Write(output, _source.AsSpan(previous, node.Start - previous));
            if (_syntax == ConfigurationSyntax.Yaml && node.Start == node.End && node.Start > 0 && _source[node.Start - 1] is (byte)':' or (byte)'-' or (byte)'?')
                Write(output, " "u8);
            Write(output, edit.Replacement);
            if (_syntax == ConfigurationSyntax.Yaml && node.End < _source.Length && _source[node.End] == '#') Write(output, " "u8);
            previous = node.End;
        }
        Write(output, _source!.AsSpan(previous));
        return output.ToArray();
    }

    private static void Write(Stream output, ReadOnlySpan<byte> bytes)
    {
        if (output.Length + bytes.Length > StrictJson.MaximumBytes) throw new ConfigurationException("configuration_document_limit");
        output.Write(bytes);
    }

    private static JsonNode? Value(JsonElement element)
    {
        if (element.ValueKind is JsonValueKind.True or JsonValueKind.False) return JsonValue.Create(element.GetBoolean());
        if (element.ValueKind == JsonValueKind.Null) return null;
        var bytes = BoundedJson.Serialize(element, null);
        using var parsed = StrictJson.Parse(bytes);
        return JsonNode.Parse(bytes);
    }

    private static void Replace(JsonNode? root, IReadOnlyList<object> path, JsonNode? value)
    {
        var parent = root;
        for (var index = 0; index < path.Count - 1; index++)
            parent = path[index] is string name ? parent![name] : parent![(int)path[index]];
        if (path[^1] is string property) parent![property] = value;
        else parent![(int)path[^1]] = value;
    }

    private static void VerifyIdentityPaths(ConfigurationSpanNode before, ConfigurationSpanNode after, IEnumerable<ConfigurationSelector> selectors)
    {
        static IReadOnlyList<object>? Resolve(ConfigurationSpanNode root, ConfigurationSelector selector)
        {
            try { return root.Resolve(selector).Path; }
            catch (ConfigurationException error) when (error.Message == "configuration_selector_not_found") { return null; }
        }
        foreach (var selector in selectors)
        {
            var oldPath = Resolve(before, selector);
            var nextPath = Resolve(after, selector);
            if ((oldPath is null) != (nextPath is null) || oldPath is not null && !oldPath.SequenceEqual(nextPath!))
                throw new ConfigurationException("configuration_selector_identity_changed");
        }
    }

    public override string ToString() => nameof(ConfigurationDocument);
    public void Dispose()
    {
        lock (_gate)
        {
            if (_source is null) return;
            CryptographicOperations.ZeroMemory(_source); _source = null; _root = null;
        }
    }
    private sealed record BoundEdit(ResolvedConfigurationNode Target, JsonNode? Value, byte[] Replacement);
}

internal static class ConfigurationPropertyInsertion
{
    internal static (int Offset, byte[] Bytes) Create(byte[] source, ConfigurationSyntax syntax,
        ResolvedConfigurationNode missing, JsonElement value, int preceding)
    {
        var parent = missing.Node;
        if (syntax == ConfigurationSyntax.Ini)
            return IniConfigurationSpans.Insert(source, parent.End, (string)missing.Path[^1], value);
        var name = JsonSerializer.Serialize((string)missing.Path[^1]);
        var content = Encoding.UTF8.GetString(BoundedJson.Serialize(value, null));
        if (syntax != ConfigurationSyntax.Yaml || source[parent.Start] == '{')
        {
            var offset = parent.Properties!.Count == 0 ? parent.Start + 1 : parent.Properties.Values.Max(node => node.End);
            var comma = parent.Properties.Count > 0 || preceding > 0 ? "," : "";
            return (offset, Encoding.UTF8.GetBytes(comma + name + ":" + content));
        }
        var lineStart = parent.Start;
        while (lineStart > 0 && source[lineStart - 1] != '\n') lineStart--;
        var indent = parent.Start - lineStart;
        if (lineStart == 0 && source.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) indent -= 3;
        var lineEnd = parent.End;
        while (lineEnd < source.Length && source[lineEnd] != '\n') lineEnd++;
        var newline = source.AsSpan().Contains((byte)'\r') ? "\r\n" : "\n";
        var prefix = lineEnd == source.Length ? newline : "";
        var insertion = prefix + new string(' ', indent) + name + ": " + content + newline;
        return (lineEnd < source.Length ? lineEnd + 1 : lineEnd, Encoding.UTF8.GetBytes(insertion));
    }
}


internal sealed record DocumentPatch(ConfigurationRevisionChange Change, OperationIdentity Operation, byte[] Bytes,
    string Digest, bool HasChanges) : IDisposable
{
    public void Dispose() => CryptographicOperations.ZeroMemory(Bytes);

    public override string ToString() => nameof(DocumentPatch);
}
