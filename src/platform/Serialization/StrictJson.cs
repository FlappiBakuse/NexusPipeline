using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.Json;
using System.Text.Encodings.Web;
using System.Text.Unicode;

namespace NexusPipeline.Platform.Serialization;

public static class StrictJson
{
    private static readonly JsonSerializerOptions SourceJson = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };
    private static readonly JsonSerializerOptions FrozenOptions = new()
    {
        RespectNullableAnnotations = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private static readonly JsonSerializerOptions ContractOptions = new(FrozenOptions)
    {
        MaxDepth = MaximumDepth,
        AllowDuplicateProperties = false,
        Converters = { new ContractStringConverter(), new ContractElementConverter() }
    };
    private static readonly ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> ExactOptions = new();

    internal static T ReadContract<T>(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length is < 1 or > MaximumBytes) throw new JsonException("invalid_json_size");
        return JsonSerializer.Deserialize<T>(bytes, ContractOptions) ?? throw new JsonException("null_contract");
    }

    internal static T ReadFrozen<T>(ReadOnlyMemory<byte> bytes)
    {
        using var document = Parse(bytes);
        return ReadFrozen<T>(document.RootElement);
    }

    internal static T ReadFrozen<T>(JsonElement value) =>
        value.Deserialize<T>(FrozenOptions) ?? throw new JsonException("null_contract");

    internal static T? DecodeExact<T>(JsonElement value, JsonSerializerOptions options) =>
        value.Deserialize<T>(ExactOptions.GetValue(options, CreateExactOptions));

    private static JsonSerializerOptions CreateExactOptions(JsonSerializerOptions options) => new(options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        TypeInfoResolver = (options.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver()).WithAddedModifier(RequireSerializedMembers)
    };

    private static void RequireSerializedMembers(JsonTypeInfo type)
    {
        foreach (var property in type.Properties)
        {
            if (property.Get is null || property.Set is null || property.ShouldSerialize is not null || property.IsExtensionData)
                continue;
            if (type.Options.DefaultIgnoreCondition == JsonIgnoreCondition.WhenWritingDefault ||
                type.Options.DefaultIgnoreCondition == JsonIgnoreCondition.WhenWritingNull &&
                    (!property.PropertyType.IsValueType || Nullable.GetUnderlyingType(property.PropertyType) is not null))
                continue;
            property.IsRequired = true;
        }
    }

    public const int MaximumBytes = 2 * 1024 * 1024;
    public const int MaximumDepth = 64;
    public const int MaximumStringBytes = 256 * 1024;

    internal static bool ReadUtc(string? value, out DateTimeOffset timestamp) =>
        DateTimeOffset.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out timestamp);

    internal static byte[] CanonicalBytes(JsonElement value)
    {
        using var output = new MemoryStream();
        using var writer = new Utf8JsonWriter(output);
        WriteCanonical(value, writer);
        writer.Flush();
        return output.ToArray();
    }

    private static void WriteCanonical(JsonElement value, Utf8JsonWriter writer)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in value.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal))
            {
                writer.WritePropertyName(property.Name);
                WriteCanonical(property.Value, writer);
            }
            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in value.EnumerateArray()) WriteCanonical(item, writer);
            writer.WriteEndArray();
        }
        else value.WriteTo(writer);
    }

    public static JsonDocument Parse(ReadOnlyMemory<byte> bytes)
        => Parse(bytes, MaximumBytes, MaximumStringBytes, false);

    internal static JsonDocument Parse(ReadOnlyMemory<byte> bytes, int maximumBytes, int maximumStringBytes,
        bool preserveSyntaxLocation)
    {
        if (maximumBytes is < 1 or > 32 * 1024 * 1024 || maximumStringBytes < 1 || maximumStringBytes > maximumBytes ||
            bytes.Length == 0 || bytes.Length > maximumBytes)
            throw new JsonException("invalid_json_size");
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(bytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = false,
                CommentHandling = JsonCommentHandling.Disallow,
                MaxDepth = MaximumDepth
            });
        }
        catch (JsonException) when (!preserveSyntaxLocation)
        {
            throw new JsonException("invalid_json");
        }
        try
        {
            Inspect(document.RootElement, maximumStringBytes);
            return document;
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    internal static string ReadSource(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length is < 1 or > 8 * 1024 * 1024) throw new JsonException("invalid_source_json_size");
        using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions
            { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip, MaxDepth = MaximumDepth });
        Inspect(document.RootElement, MaximumStringBytes);
        return document.RootElement.ValueKind == JsonValueKind.Object
            ? JsonSerializer.Serialize(document.RootElement, SourceJson) : throw new JsonException("invalid_source_json_object");
    }

    private static void Inspect(JsonElement element, int maximumStringBytes)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!names.Add(property.Name))
                        throw new JsonException("duplicate_json_member");
                    CheckString(property.Name, MaximumStringBytes);
                    Inspect(property.Value, maximumStringBytes);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    Inspect(item, maximumStringBytes);
                break;
            case JsonValueKind.Number:
                if (!element.TryGetDouble(out var number) || !double.IsFinite(number))
                    throw new JsonException("non_finite_json_number");
                break;
            case JsonValueKind.String:
                CheckString(element.GetString()!, maximumStringBytes);
                break;
        }
    }

    private static void CheckString(string value, int maximumBytes)
    {
        if (Encoding.UTF8.GetByteCount(value) > maximumBytes)
            throw new JsonException("json_string_limit");
    }

    private sealed class ContractStringConverter : JsonConverter<string>
    {
        public override string Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.TokenType == JsonTokenType.String ? ReadString(ref reader) : throw new JsonException("invalid_json_string");

        public override string ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            ReadString(ref reader);

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteStringValue(value);

        private static string ReadString(ref Utf8JsonReader reader)
        {
            var value = reader.GetString()!;
            CheckString(value, MaximumStringBytes);
            return value;
        }
    }

    private sealed class ContractElementConverter : JsonConverter<JsonElement>
    {
        public override JsonElement Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            Inspect(document.RootElement, MaximumStringBytes);
            return document.RootElement.Clone();
        }

        public override void Write(Utf8JsonWriter writer, JsonElement value, JsonSerializerOptions options) => value.WriteTo(writer);
    }
}

internal sealed class CanonicalStringEnumConverter(JsonNamingPolicy? namingPolicy) : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
        (JsonConverter)Activator.CreateInstance(typeof(CanonicalStringEnumConverter<>).MakeGenericType(typeToConvert), namingPolicy)!;
}

internal sealed class CanonicalStringEnumConverter<T>(JsonNamingPolicy? namingPolicy) : JsonConverter<T> where T : struct, Enum
{
    private readonly Dictionary<string, T> _values = Enum.GetNames<T>().ToDictionary(
        name => namingPolicy?.ConvertName(name) ?? name, Enum.Parse<T>, StringComparer.Ordinal);

    public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String && _values.TryGetValue(reader.GetString()!, out var value))
            return value;
        throw new JsonException("invalid_enum_value");
    }

    public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
    {
        var name = Enum.GetName(value) ?? throw new JsonException("invalid_enum_value");
        writer.WriteStringValue(namingPolicy?.ConvertName(name) ?? name);
    }
}
