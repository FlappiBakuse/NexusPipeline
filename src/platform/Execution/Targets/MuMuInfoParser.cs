using System.Text.Json;
using System.Globalization;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Platform.Execution;

internal enum MuMuInstanceState { Stopped, Starting, Ready }
internal sealed record MuMuLiveInstance(MuMuInstanceState State, bool HasMapping);

internal static class MuMuInfoParser
{
    internal static string[] InstanceArguments(int index) => ["info", "-v", index.ToString(CultureInfo.InvariantCulture)];

    internal static MuMuLiveInstance ReadLiveInstance(string stdout, int index, string endpoint)
    {
        try
        {
            using var document = ReadInfo(stdout.TrimStart('\ufeff'), endpoint, out var port);
            var row = document.RootElement;
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("index", out var selector) ||
                Number(selector) != index || !row.TryGetProperty("is_process_started", out var process) ||
                !row.TryGetProperty("is_android_started", out var android) ||
                process.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                android.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) throw Invalid();
            if (!process.GetBoolean())
                return !android.GetBoolean() ? new(MuMuInstanceState.Stopped, false) : throw Invalid();

            var ready = android.GetBoolean();
            var hasPort = row.TryGetProperty("adb_port", out var value) && Number(value) is > 0;
            if (!hasPort && !ready) return new(MuMuInstanceState.Starting, false);
            if (!hasPort || Number(value) != port || !row.TryGetProperty("adb_host_ip", out var host) ||
                host.ValueKind != JsonValueKind.String || host.GetString() != "127.0.0.1" ||
                ExecutionAndroidCommands.Endpoint(endpoint) != "127.0.0.1:" + port.ToString(CultureInfo.InvariantCulture)) throw Invalid();
            return new(ready ? MuMuInstanceState.Ready : MuMuInstanceState.Starting, true);
        }
        catch (JsonException error) { throw new IOException("emulator_mapping_changed", error); }

        static IOException Invalid() => new("emulator_mapping_changed");
        static int? Number(JsonElement value) => value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out var number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) => number,
            _ => null
        };
    }

    internal static void RequireCaptureMapping(string stdout, long index, string endpoint)
    {
        if (index is < 0 or > int.MaxValue) throw new IOException("execution_capture_mapping_unverified");
        using var parsed = ReadInfo(stdout, endpoint, out var port);
        var mapping = FindMapping(parsed.RootElement, port);
        if (mapping.Name != index.ToString(System.Globalization.CultureInfo.InvariantCulture))
            throw new IOException("execution_capture_mapping_unverified");
        var row = mapping.Value;
        if (!row.TryGetProperty("is_process_started", out var process) || process.ValueKind != JsonValueKind.True ||
            !row.TryGetProperty("is_android_started", out var android) || android.ValueKind != JsonValueKind.True)
            throw new IOException("execution_capture_mapping_unverified");
    }

    internal static string Parse(string stdout, string endpoint)
    {
        using var parsed = ReadInfo(stdout, endpoint, out var port);
        return FindMapping(parsed.RootElement, port).Name;
    }

    private static JsonDocument ReadInfo(string stdout, string endpoint, out int port)
    {
        var uri = new Uri("http://" + ExecutionAndroidCommands.Endpoint(endpoint));
        if (!uri.IsLoopback) throw new IOException("execution_mumu_loopback_required");
        port = uri.Port;
        return StrictJson.Parse(System.Text.Encoding.UTF8.GetBytes(stdout));
    }

    private static JsonProperty FindMapping(JsonElement root, int endpointPort)
    {
        if (root.ValueKind != JsonValueKind.Object) throw new IOException("execution_mumu_info_invalid");
        var matches = new List<JsonProperty>();
        foreach (var property in root.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.Object) throw new IOException("execution_mumu_info_invalid");
            if (!property.Value.TryGetProperty("adb_port", out var port)) continue;
            if (!port.TryGetInt32(out var number) || number is < 1 or > 65535) throw new IOException("execution_mumu_info_invalid");
            if (number != endpointPort) continue;
            if (property.Name.Length is < 1 or > 10 || property.Name.Any(character => character is < '0' or > '9') ||
                !int.TryParse(property.Name, out var index) || index < 0 || property.Name != index.ToString(System.Globalization.CultureInfo.InvariantCulture))
                throw new IOException("execution_mumu_index_invalid");
            matches.Add(property);
        }
        if (matches.Count != 1) throw new IOException("execution_mumu_mapping_unproven");
        return matches[0];
    }
}
