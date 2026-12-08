using Acornima.Ast;
using Jint;
using Jint.Native;
using Jint.Runtime.Interop;
using NexusPipeline.Core.Execution;
using System.Runtime.Versioning;
using System.Text.Json;

namespace NexusPipeline.Platform.Execution.Judgement;

[SupportedOSPlatform("windows")]
internal static class JudgementJavascript
{
    internal static BusinessJudgementResult Evaluate(JudgementSettings settings, JsonElement input,
        JudgementProbes probes, Lazy<Prepared<Script>> script, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var engine = new Engine(options => options.Strict().LimitMemory(32 * 1024 * 1024)
            .MaxStatements(1_000_000).LimitRecursion(128)
            .TimeoutInterval(TimeSpan.FromSeconds(settings.TimeoutSeconds)).CancellationToken(cancellationToken));
        engine.SetValue("__nexusInputValue", ConvertInput(engine, input, cancellationToken));
        engine.Execute("const __nexusInput = __nexusInputValue; delete globalThis.__nexusInputValue;");
        Install(engine, settings, input, probes, cancellationToken);
        engine.Execute(script.Value);
        var result = engine.Evaluate("JSON.stringify(globalThis.nexusJudge(__nexusInput))").AsString();
        cancellationToken.ThrowIfCancellationRequested();
        using var document = Serialization.StrictJson.Parse(JudgementJson.Utf8.GetBytes(result));
        return JudgementJson.ReadResult(document.RootElement);
    }

    private static JsValue ConvertInput(Engine engine, JsonElement input, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        switch (input.ValueKind)
        {
            case JsonValueKind.Object:
                var result = engine.Intrinsics.Object.Construct([]);
                foreach (var property in input.EnumerateObject())
                    if (!result.CreateDataProperty(property.Name, ConvertInput(engine, property.Value, cancellationToken)))
                        throw new JsonException("judgement_input_property_rejected");
                return result;
            case JsonValueKind.Array:
                return new JsArray(engine, input.EnumerateArray().Select(value => ConvertInput(engine, value, cancellationToken)).ToArray());
            case JsonValueKind.String: return input.GetString()!;
            case JsonValueKind.Number: return input.GetDouble();
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            case JsonValueKind.Null: return JsValue.Null;
            default: throw new JsonException("judgement_input_unrecognized");
        }
    }

    private static void Install(Engine engine, JudgementSettings settings, JsonElement input,
        JudgementProbes bridge, CancellationToken cancellation)
    {
        RegisterConsole(engine, cancellation);
        JsValue Convert(JsonElement value) => ConvertInput(engine, value, cancellation);
        var serializer = new Jint.Native.Json.JsonSerializer(engine);
        JsValue Probe(string method, JsValue[] arguments)
        {
            cancellation.ThrowIfCancellationRequested();
            if (arguments.Length > 1) throw new IOException("judgement_probe_options_invalid");
            var value = arguments.Length == 0 ? engine.Intrinsics.Object.Construct([]) : arguments[0];
            var encoded = serializer.Serialize(value);
            if (!encoded.IsString() || encoded.AsString().Length > 4096) throw new IOException("judgement_probe_options_invalid");
            var bytes = JudgementJson.Utf8.GetBytes(encoded.AsString());
            using var document = Serialization.StrictJson.Parse(bytes);
            return Convert(bridge.Call(method, document.RootElement));
        }
        var probes = engine.Intrinsics.Object.Construct([]);
        probes.CreateDataProperty("processes", new ClrFunction(engine, "processes", (_, arguments) => Probe("processes", arguments)));
        probes.CreateDataProperty("windows", new ClrFunction(engine, "windows", (_, arguments) => Probe("windows", arguments)));
        probes.CreateDataProperty("httpGet", new ClrFunction(engine, "httpGet", (_, arguments) => Probe("httpGet", arguments)));
        var nexus = engine.Intrinsics.Object.Construct([]);
        nexus.CreateDataProperty("files", CreateFiles(engine, new(settings, input, cancellation), Convert));
        nexus.CreateDataProperty("probes", probes);
        engine.SetValue("nexus", nexus);
        engine.Execute("Object.freeze(nexus.files); Object.freeze(nexus.probes); Object.freeze(nexus);");
    }

    private static Jint.Native.Object.ObjectInstance CreateFiles(Engine engine, JudgementFileAccess access, Func<JsonElement, JsValue> convert)
    {
        var files = engine.Intrinsics.Object.Construct([]);
        files.CreateDataProperty("readText", new ClrFunction(engine, "readText", (_, arguments) =>
        {
            if (arguments.Length != 1 || !arguments[0].IsString()) return JsValue.Null;
            var text = access.ReadText(arguments[0].AsString()); return text is null ? JsValue.Null : (JsValue)text;
        }));
        files.CreateDataProperty("writeText", new ClrFunction(engine, "writeText", (_, arguments) =>
            arguments.Length == 2 && arguments[0].IsString() && arguments[1].IsString() &&
            access.WriteText(arguments[0].AsString(), arguments[1].AsString())));
        files.CreateDataProperty("list", new ClrFunction(engine, "list", (_, arguments) =>
            arguments.Length == 0 ? convert(access.Files) : JsValue.Null));
        return files;
    }

    private static void RegisterConsole(Engine engine, CancellationToken cancellation)
    {
        var console = engine.Intrinsics.Object.Construct([]);
        var bytes = 0;
        var calls = 0;
        foreach (var level in new[] { "log", "info", "warn", "error", "debug" })
        {
            console.CreateDataProperty(level, new ClrFunction(engine, level, (_, arguments) =>
            {
                cancellation.ThrowIfCancellationRequested();
                if (++calls > 128) throw new IOException("judgement_console_limit");
                foreach (var argument in arguments)
                {
                    bytes += JudgementJson.Utf8.GetByteCount(Jint.Runtime.TypeConverter.ToString(argument)) + 1;
                    if (bytes > 16384) throw new IOException("judgement_console_limit");
                }
                return JsValue.Undefined;
            }));
        }
        engine.SetValue("console", console);
        engine.Execute("Object.freeze(console);");
    }
}
