using NexusPipeline.Platform.Storage;
using System.Text;
using System.Text.Json;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Notifications;

namespace NexusPipeline.Platform.Settings;

internal static class ConfigDocuments
{
    private static readonly Dictionary<string, string> References = new(StringComparer.Ordinal)
    {
        ["rootId"] = "roots.json", ["userId"] = "accounts.json", ["accountId"] = "accounts.json",
        ["scriptId"] = "scripts.json", ["scriptIds"] = "scripts.json", ["bindingId"] = "bindings.json",
        ["bindingIds"] = "bindings.json", ["queueId"] = "queues.json", ["queueIds"] = "queues.json",
        ["notificationTaskId"] = "notifications.json"
    };

    internal static IReadOnlyList<RuntimeConfigDiagnostic> Parse(Dictionary<string, byte[]> contents, Guid instanceId,
        out IReadOnlyDictionary<string, JsonElement> documents, out AutomationConfigStore.Definitions? automation,
        out HostSettings? settings, out bool debugEnabled)
    {
        var parsed = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var identities = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
        var errors = new List<RuntimeConfigDiagnostic>();
        NotificationConfigDocument? notifications = null;
        settings = null;
        debugEnabled = false;
        foreach (var (name, bytes) in contents)
        {
            try
            {
                using var strict = StrictJson.Parse(bytes, StrictJson.MaximumBytes, StrictJson.MaximumStringBytes,
                    preserveSyntaxLocation: true);
                var value = strict.RootElement;
                if (name == HostSettingsDocument.FileName) settings = HostSettingsDocument.Decode(value, out value, out debugEnabled);
                else if (name == "interface.json") _ = InterfacePreferences.ParseValues(value, instanceId);
                else if (name == NotificationConfigDocument.FileName)
                {
                    notifications = NotificationConfigDocument.Decode(value);
                    identities[name] = notifications.Tasks.Select(task => task.Id).ToHashSet();
                }
                else if (name != "emulators.json") identities[name] = ReadIds(value);
                parsed[name] = value.Clone();
            }
            catch (JsonException error)
            {
                errors.Add(new(name, error.LineNumber.GetValueOrDefault() + 1,
                    error.LineNumber is null ? error.Message : "config_json_invalid", error.Path));
            }
            catch (Exception error) when (error is HostSettingsException or ArgumentException or InvalidOperationException or
                NexusPipeline.Core.Notifications.NotificationTaskException)
            {
                errors.Add(new(name, 1, error is HostSettingsException ? error.Message : "config_values_invalid", null));
            }
        }

        foreach (var (name, value) in parsed)
        {
            if (name is "settings.json" or "interface.json") continue;
            _ = CheckReferences(value, (member, reference) =>
            {
                if (!identities.TryGetValue(References[member], out var known) ||
                    reference.ValueKind == JsonValueKind.String && reference.TryGetGuid(out var id) && known.Contains(id)) return true;
                errors.Add(new(name, ReferenceLine(contents[name], member, reference), "config_reference_missing", member));
                return false;
            });
        }
        documents = parsed;
        automation = null;
        if (AutomationConfigStore.Files.All(parsed.ContainsKey) &&
            errors.All(issue => !AutomationConfigStore.Files.Contains(issue.FileName)))
        {
            try
            {
                try { automation = AutomationConfigStore.DecodeDocuments(parsed, notifications); }
                catch (JsonException error) when (error.Message == "notification_route_source_missing")
                {
                    errors.Add(new(NotificationConfigDocument.FileName, 1, error.Message, null));
                    automation = AutomationConfigStore.DecodeDocuments(parsed, null);
                }
            }
            catch (JsonException error)
            {
                errors.Add(new(DefinitionFile(error.Message, error.Path), error.LineNumber.GetValueOrDefault() + 1,
                    "automation_config_values_invalid", error.Path));
            }
            catch (Exception error) when (error is NexusPipeline.Core.Automation.AutomationDefinitionException or
                NexusPipeline.Core.Notifications.NotificationTaskException or NexusPipeline.Core.Configuration.ConfigurationException or
                ArgumentException or InvalidOperationException or NullReferenceException)
            {
                errors.Add(new(DefinitionFile(error.Message, null), 1, "automation_config_values_invalid", null));
            }
        }
        return errors;
    }

    private static string DefinitionFile(string message, string? member)
    {
        if (message.Contains("user", StringComparison.Ordinal) || message.Contains("avatar", StringComparison.Ordinal)) return "accounts.json";
        if (message.StartsWith("notification_route_", StringComparison.Ordinal)) return NotificationConfigDocument.FileName;
        if (message.Contains("binding", StringComparison.Ordinal)) return "bindings.json";
        if (message.Contains("queue", StringComparison.Ordinal)) return "queues.json";
        if (message.Contains("schedule", StringComparison.Ordinal)) return "schedules.json";
        if (message.StartsWith("emulator_", StringComparison.Ordinal)) return "emulators.json";
        if (message.Contains("root", StringComparison.Ordinal)) return "roots.json";
        return member == "$.path" ? "roots.json" : "scripts.json";
    }

    private static HashSet<Guid> ReadIds(JsonElement values)
    {
        if (values.ValueKind != JsonValueKind.Array) throw new JsonException("config_array_required");
        var result = new HashSet<Guid>();
        foreach (var value in values.EnumerateArray())
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty("id", out var field) ||
                field.ValueKind != JsonValueKind.String || !field.TryGetGuid(out var id) || id == Guid.Empty || !result.Add(id))
                throw new JsonException("config_id_invalid_or_duplicate");
        return result;
    }

    private static bool CheckReferences(JsonElement value, Func<string, JsonElement, bool> check)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                if (!CheckReferences(item, check)) return false;
        }
        else if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in value.EnumerateObject())
            {
                if (!References.ContainsKey(property.Name))
                {
                    if (!CheckReferences(property.Value, check)) return false;
                    continue;
                }
                if (property.Value.ValueKind == JsonValueKind.Array)
                {
                    if (!property.Value.EnumerateArray().All(item => check(property.Name, item))) return false;
                }
                else if (!check(property.Name, property.Value)) return false;
            }
        }
        return true;
    }

    private static long ReferenceLine(byte[] bytes, string member, JsonElement reference)
    {
        var reader = new Utf8JsonReader(bytes);
        var raw = Encoding.UTF8.GetBytes(reference.GetRawText());
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName || !reader.ValueTextEquals(member)) continue;
            reader.Read();
            var offset = checked((int)reader.TokenStartIndex);
            if (reader.TokenType == JsonTokenType.StartArray)
            {
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    offset = checked((int)reader.TokenStartIndex);
                    if (bytes.AsSpan(offset).StartsWith(raw)) return LineAt(bytes, offset);
                }
            }
            else if (bytes.AsSpan(offset).StartsWith(raw)) return LineAt(bytes, offset);
        }
        return 1;
    }

    private static long LineAt(byte[] bytes, int offset) => 1L + bytes.AsSpan(0, offset).Count((byte)'\n');
}

internal static class HostSettingsDocument
{
    internal const string FileName = "settings.json";

    internal static HostSettings Decode(JsonElement disk, out JsonElement business, out bool debugEnabled)
    {
        if (disk.ValueKind != JsonValueKind.Object) throw new JsonException("settings_shape_invalid");
        business = disk;
        var enabled = false;
        if (disk.TryGetProperty("debug", out var debug))
        {
            if (debug.ValueKind != JsonValueKind.Object || debug.EnumerateObject().Count() != 1 ||
                !debug.TryGetProperty("enabled", out var value) || value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new JsonException("settings_debug_invalid");
            enabled = value.GetBoolean();
            business = JsonSerializer.SerializeToElement(disk.EnumerateObject().Where(property => property.Name != "debug")
                .ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal));
        }
        var settings = business.Deserialize<HostSettings>(RuntimeDocumentFile.Json) ?? throw new JsonException("settings_shape_invalid");
        HostSettingsPolicy.Validate(settings);
        debugEnabled = enabled;
        return settings;
    }

    internal static byte[] Encode(HostSettings settings, bool debugEnabled) => debugEnabled
        ? WithDebug(JsonSerializer.SerializeToElement(settings, RuntimeDocumentFile.Json))
        : RuntimeDocumentFile.Encode(settings);

    internal static byte[] WithDebug(JsonElement business)
    {
        var members = business.EnumerateObject().ToDictionary(property => property.Name, property => property.Value, StringComparer.Ordinal);
        members.Add("debug", JsonSerializer.SerializeToElement(new { enabled = true }));
        return RuntimeDocumentFile.Encode(members);
    }
}
