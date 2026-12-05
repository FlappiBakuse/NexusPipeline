using System.Text;
using System.Globalization;

namespace NexusPipeline.Platform.Storage;

internal static class RuntimeFileNames
{
    private const string UnsafeCharacters = "/\\:*?\"<>|";
    private static readonly UTF8Encoding ResourceEncoding = new(false, true);

    internal static string ProfileDirectory(string displayName, Guid id) => $"{DisplayPrefix(displayName)}_{id.ToString("N")[..8]}";

    internal static string EncodeResourceId(string resourceId)
    {
        if (string.IsNullOrWhiteSpace(resourceId) || resourceId.Length > 120 || resourceId.Any(char.IsControl))
            throw new ArgumentException("configuration_resource_id_invalid", nameof(resourceId));
        var bytes = ResourceEncoding.GetBytes(resourceId);
        var encoded = new StringBuilder(bytes.Length);
        for (var index = 0; index < bytes.Length; index++)
        {
            var value = (char)bytes[index];
            if ((value is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-') ||
                value == '.' && index != bytes.Length - 1)
                encoded.Append(value);
            else encoded.Append('%').Append(bytes[index].ToString("X2", CultureInfo.InvariantCulture));
        }
        var name = encoded.ToString();
        if (IsDeviceName(name))
            name = $"%{bytes[0].ToString("X2", CultureInfo.InvariantCulture)}{name[1..]}";
        if (name.Length <= 255) return name;

        // Pack long IDs in the case-invariant private-use range to stay within one NTFS component.
        encoded.Clear().Append('~');
        foreach (var unit in resourceId)
            encoded.Append((char)(0xe000 + (unit >> 8))).Append((char)(0xe000 + (unit & 0xff)));
        return encoded.ToString();
    }

    internal static string DecodeResourceId(string name)
    {
        if (!IsLeaf(name)) throw new IOException("configuration_resource_name_invalid");
        var decoded = name[0] == '~' ? DecodeCompactResourceId(name) : DecodeEscapedResourceId(name);
        if (EncodeResourceId(decoded) != name) throw new IOException("configuration_resource_name_invalid");
        return decoded;
    }

    private static string DecodeCompactResourceId(string name)
    {
        if (name.Length % 2 == 0 || name.AsSpan(1).ContainsAnyExceptInRange('\ue000', '\ue0ff'))
            throw new IOException("configuration_resource_name_invalid");
        var units = new char[(name.Length - 1) / 2];
        for (var index = 0; index < units.Length; index++)
            units[index] = (char)(((name[index * 2 + 1] - 0xe000) << 8) | (name[index * 2 + 2] - 0xe000));
        return new string(units);
    }

    private static string DecodeEscapedResourceId(string name)
    {
        Span<byte> bytes = stackalloc byte[name.Length];
        var length = 0;
        for (var index = 0; index < name.Length; index++)
        {
            if (name[index] == '%')
            {
                if (index + 2 >= name.Length || !byte.TryParse(name.AsSpan(index + 1, 2), NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out bytes[length++])) throw new IOException("configuration_resource_name_invalid");
                index += 2;
            }
            else if (char.IsAscii(name[index])) bytes[length++] = (byte)name[index];
            else throw new IOException("configuration_resource_name_invalid");
        }
        try { return ResourceEncoding.GetString(bytes[..length]); }
        catch (DecoderFallbackException error) { throw new IOException("configuration_resource_name_invalid", error); }
    }

    internal static string DisplayPrefix(string displayName)
    {
        var prefix = new StringBuilder(32);
        foreach (var rune in displayName.EnumerateRunes())
        {
            if (prefix.Length + rune.Utf16SequenceLength > 32) break;
            if (Rune.IsControl(rune) || rune.IsAscii && UnsafeCharacters.Contains((char)rune.Value)) prefix.Append('_');
            else prefix.Append(rune.ToString());
        }
        if (prefix.Length == 0) return "_";
        for (var index = prefix.Length - 1; index >= 0 && prefix[index] is ' ' or '.'; index--) prefix[index] = '_';
        var name = prefix.ToString();
        return IsDeviceName(name) ? "_" : name;
    }

    internal static bool IsLeaf(string name) => name is { Length: > 0 and <= 255 } &&
        name[^1] is not (' ' or '.') && !IsDeviceName(name) &&
        !name.Any(character => char.IsControl(character) || UnsafeCharacters.Contains(character));

    private static bool IsDeviceName(string value)
    {
        var dot = value.IndexOf('.');
        var stem = (dot < 0 ? value : value[..dot]).TrimEnd(' ').ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) &&
            stem[3] is >= '0' and <= '9' or '¹' or '²' or '³';
    }
}
