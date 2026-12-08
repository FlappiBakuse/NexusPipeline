using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Serialization;
using System.Collections.Immutable;
using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using NexusPipeline.Platform.Serialization.Protocol;
using NexusPipeline.Platform.Emulation;

namespace NexusPipeline.Platform.Execution;

internal enum ExecutionAndroidDriver { GenericAdb, MuMu }
internal enum ExecutionAndroidAction { Connect, LaunchDevice, DeviceState, StartApplication, Foreground, StopApplication, Shutdown, OfflineProbe, Screenshot }
internal sealed record ExecutionAndroidCommand(ExecutionAndroidAction Action, ImmutableArray<string> Arguments);

internal static class ExecutionAndroidCommands
{
    internal static bool SupportsDevicePower(EmulatorTargetFrozen emulator) =>
        emulator is { Launch: not null, Quit: not null } && !EmulatorTargetProof.RequiresDesktopTransport(emulator.Selection);

    internal static bool ManagedMuMuProbe(ExecutionTargetAndroid target, ExecutionAndroidAction action) =>
        target.Emulator?.Selection.Vendor == "mumu" && action is ExecutionAndroidAction.DeviceState or ExecutionAndroidAction.OfflineProbe;

    internal static ImmutableArray<string> RouteAdb(ExecutionTargetAndroid target, ImmutableArray<string> arguments)
    {
        if (target.Emulator is not { } emulator || !EmulatorTargetProof.RequiresDesktopTransport(emulator.Selection)) return arguments;
        if (emulator.AdbServerPort is not (>= 1 and <= 65535 and not 5037) || target.Driver != "genericAdb")
            throw new IOException("execution_emulator_adb_server_unbound");
        return ["-H", "127.0.0.1", "-P", emulator.AdbServerPort.Value.ToString(CultureInfo.InvariantCulture), .. arguments];
    }

    internal static string Endpoint(string value)
    {
        if (value is null || value.Length is < 3 or > 512 || value.Any(char.IsWhiteSpace) || value.Any(char.IsControl) ||
            !Uri.TryCreate("http://" + value, UriKind.Absolute, out var uri) || uri.AbsolutePath != "/" ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.Port is < 1 or > 65535 ||
            value.LastIndexOf(':') < 1 || !int.TryParse(value[(value.LastIndexOf(':') + 1)..], out var port) || port != uri.Port)
            throw new ArgumentException("execution_android_endpoint_invalid");
        var host = IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address) ? address.ToString() : uri.IdnHost.ToLowerInvariant();
        return host.Contains(':') ? "[" + host + "]:" + port : host + ":" + port;
    }

    internal static ExecutionAndroidCommand Generic(string endpoint, ExecutionAndroidAction action, IReadOnlyList<string> startArguments,
        string? package)
    {
        var normalized = Endpoint(endpoint); Require(action, startArguments, package);
        ImmutableArray<string> arguments = action switch
        {
            ExecutionAndroidAction.Connect => ImmutableArray.Create("connect", normalized),
            ExecutionAndroidAction.StartApplication => ImmutableArray.Create("-s", normalized, "shell", "am", "start").AddRange(startArguments),
            ExecutionAndroidAction.DeviceState => ["-s", normalized, "get-state"],
            ExecutionAndroidAction.Foreground => ["-s", normalized, "shell", "dumpsys", "window"],
            ExecutionAndroidAction.StopApplication => ["-s", normalized, "shell", "am", "force-stop", package!],
            ExecutionAndroidAction.Shutdown => ["-s", normalized, "shell", "reboot", "-p"],
            ExecutionAndroidAction.OfflineProbe => ["-s", normalized, "shell", "echo", "ok"],
            ExecutionAndroidAction.Screenshot => ["-s", normalized, "exec-out", "screencap", "-p"],
            _ => throw new ArgumentException("execution_android_action_invalid")
        };
        if (action == ExecutionAndroidAction.StopApplication && Protected(package!)) throw new InvalidOperationException("execution_android_package_protected");
        return new(action, arguments);
    }

    internal static ExecutionAndroidCommand DeriveFrozen(ExecutionTargetAndroid frozen, ExecutionAndroidAction action)
    {
        ArgumentNullException.ThrowIfNull(frozen);
        if (frozen.Tool is null || frozen.Endpoint != Endpoint(frozen.Endpoint))
            throw new ArgumentException("execution_android_frozen_target_invalid");
        var emulator = frozen.Emulator;
        if (emulator is not null && !SupportsDevicePower(emulator) &&
            action is ExecutionAndroidAction.LaunchDevice or ExecutionAndroidAction.Shutdown or ExecutionAndroidAction.OfflineProbe)
            throw new IOException("execution_emulator_power_control_unavailable");
        if (frozen.Driver == "genericAdb")
        {
            if (frozen.Mapping is not null) throw new ArgumentException("execution_android_mapping_unexpected");
            if (emulator is not null)
            {
                var selected = action == ExecutionAndroidAction.LaunchDevice ? emulator.Launch : action == ExecutionAndroidAction.Shutdown ? emulator.Quit : null;
                if (selected is not null) return new(action, selected.Arguments.ToImmutableArray());
                if (ManagedMuMuProbe(frozen, action))
                {
                    if (emulator.Launch?.Arguments is not ["control", "-v", var selector, "launch"] ||
                        !int.TryParse(selector, NumberStyles.None, CultureInfo.InvariantCulture, out var index))
                        throw new IOException("emulator_mapping_changed");
                    return new(action, [.. MuMuInfoParser.InstanceArguments(index)]);
                }
            }
            var command = Generic(frozen.Endpoint, action, frozen.StartArguments, frozen.Package);
            return command with { Arguments = RouteAdb(frozen, command.Arguments) };
        }
        if (emulator is not null || frozen.Driver != "mumu" || frozen.Mapping is not { } mapping || mapping.Index is < 0 or > int.MaxValue ||
            mapping.ManagerImageSha256 != frozen.Tool.Sha256 || mapping.EndpointPort != new Uri("http://" + Endpoint(frozen.Endpoint)).Port ||
            !new Uri("http://" + Endpoint(frozen.Endpoint)).IsLoopback)
            throw new ArgumentException("execution_mumu_mapping_unproven");
        return MuMuArguments(mapping.Index.ToString(System.Globalization.CultureInfo.InvariantCulture), action, frozen.StartArguments, frozen.Package);
    }

    private static ExecutionAndroidCommand MuMuArguments(string index, ExecutionAndroidAction action,
        IReadOnlyList<string> startArguments, string? package)
    {
        Require(action, startArguments, package);
        if (action == ExecutionAndroidAction.StopApplication && Protected(package!)) throw new InvalidOperationException("execution_android_package_protected");
        ImmutableArray<string> arguments = action switch
        {
            ExecutionAndroidAction.Connect => ["adb", "-v", index, "connect"],
            ExecutionAndroidAction.LaunchDevice => ["control", "-v", index, "launch"],
            ExecutionAndroidAction.DeviceState => ["info", "-v", index],
            ExecutionAndroidAction.StartApplication => ImmutableArray.Create("adb", "-v", index, "shell", "am", "start").AddRange(startArguments),
            ExecutionAndroidAction.Foreground => ["adb", "-v", index, "shell", "dumpsys", "window"],
            ExecutionAndroidAction.StopApplication => ["api", "-v", index, "close_app", package!],
            ExecutionAndroidAction.Shutdown => ["control", "-v", index, "shutdown"],
            ExecutionAndroidAction.OfflineProbe => ["info", "-v", index],
            ExecutionAndroidAction.Screenshot => ["adb", "-v", index, "exec-out", "screencap", "-p"],
            _ => throw new ArgumentException("execution_android_action_invalid")
        };
        return new(action, arguments);
    }

    internal static ImmutableArray<string> MuMuInfo => ["info", "-v", "all"];

    private static void Require(ExecutionAndroidAction action, IReadOnlyList<string> arguments, string? package)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        if (!Enum.IsDefined(action) || arguments.Count > 256 || arguments.Any(value => value is null || value.Length is < 1 or > 4096 ||
                value.Any(character => !(character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or
                    '_' or '.' or '/' or ':' or '@' or ',' or '+' or '%' or '=' or '-'))) ||
            package is not null && !Regex.IsMatch(package, "^[A-Za-z][A-Za-z0-9_]*(\\.[A-Za-z0-9_]+)+$", RegexOptions.CultureInvariant))
            throw new ArgumentException("execution_android_command_invalid");
        if (action is ExecutionAndroidAction.StartApplication or ExecutionAndroidAction.StopApplication or ExecutionAndroidAction.Foreground &&
            package is null) throw new ArgumentException("execution_android_package_required");
        if (action == ExecutionAndroidAction.StartApplication) RequireStartTarget(arguments, package!);
    }

    private static void RequireStartTarget(IReadOnlyList<string> arguments, string package)
    {
        var found = false;
        for (var index = 0; index < arguments.Count; index++)
        {
            var option = arguments[index];
            var count = option switch
            {
                "-n" or "--component" or "-p" or "--package" or "-a" or "-c" or "-d" or "-t" or "-f" => 1,
                "--es" or "--ei" or "--ez" or "--el" => 2,
                "-W" or "-S" => 0,
                _ => throw new ArgumentException("execution_android_start_option_unavailable")
            };
            if (arguments.Count - index - 1 < count) throw new ArgumentException("execution_android_start_option_invalid");
            if (option is "-n" or "--component")
            {
                var component = arguments[index + 1];
                var slash = component.IndexOf('/');
                if (slash < 1 || slash == component.Length - 1 || component[..slash] != package)
                    throw new ArgumentException("execution_android_start_package_changed");
                found = true;
            }
            else if (option is "-p" or "--package")
            {
                if (arguments[index + 1] != package) throw new ArgumentException("execution_android_start_package_changed");
                found = true;
            }
            index += count;
        }
        if (!found) throw new ArgumentException("execution_android_start_package_unproven");
    }

    private static bool Protected(string package) => package is "com.android.systemui" or "com.android.launcher" or "app.lawnchair" or "com.mumu.launcher";
}

internal enum ExecutionAndroidState
{
    Unknown, Connected, Online, Offline, Ready, NotReady, LaunchRequested, ApplicationStartRequested,
    ApplicationStopRequested, ShutdownRequested, Foreground, Failed, Booting
}
internal sealed record AndroidCommandResult(ExecutionAndroidAction Action,
    ExecutionAndroidState State, string? ForegroundPackage)
{
    internal TargetCommandObservation Interpretation { get; init; }
}

internal static class AndroidCommandOutput
{
    internal static AndroidCommandResult InterpretManagedMuMu(ExecutionAndroidAction action, string endpoint,
        int index, int exitCode, string stdout, string stderr)
    {
        if (exitCode != 0 || !string.IsNullOrWhiteSpace(stderr)) return Unknown(action, TargetCommandObservation.Unverified);
        try
        {
            var state = MuMuInfoParser.ReadLiveInstance(stdout, index, endpoint).State;
            if (action == ExecutionAndroidAction.OfflineProbe)
                return state == MuMuInstanceState.Stopped ? Offline(action) : Complete(action, ExecutionAndroidState.Online);
            return Complete(action, state switch
            {
                MuMuInstanceState.Ready => ExecutionAndroidState.Ready,
                MuMuInstanceState.Starting => ExecutionAndroidState.Booting,
                _ => ExecutionAndroidState.NotReady
            });
        }
        catch (IOException) { return Unknown(action, TargetCommandObservation.Unverified); }
    }

    internal static AndroidCommandResult Interpret(ExecutionAndroidAction action, ExecutionAndroidDriver driver,
        string? index, int? port, string endpoint, int exitCode, string stdout, string stderr)
    {
        var combined = stdout + "\n" + stderr;
        if (action == ExecutionAndroidAction.OfflineProbe)
        {
            if (driver == ExecutionAndroidDriver.MuMu)
            {
                if (exitCode != 0 || !string.IsNullOrWhiteSpace(stderr)) return Unknown(action, TargetCommandObservation.Unverified);
                var saved = MuMuState(stdout, index!, port!.Value);
                if (saved is { Process: false, Android: null or false }) return Offline(action);
                return saved is { Process: true, Android: null or true or false }
                    ? Complete(action, ExecutionAndroidState.Online) : Unknown(action, TargetCommandObservation.Unverified);
            }
            if (exitCode != 0 && ExplicitAdbOffline(stdout, stderr, endpoint)) return Offline(action);
            if (exitCode != 0 && HasOfflineLine(combined, endpoint))
                return Unknown(action, TargetCommandObservation.Contradictory);
            return exitCode == 0 && stdout.Trim() == "ok" && string.IsNullOrWhiteSpace(stderr)
                ? Complete(action, ExecutionAndroidState.Online) : Unknown(action, TargetCommandObservation.Unverified);
        }
        if (action == ExecutionAndroidAction.DeviceState && driver == ExecutionAndroidDriver.GenericAdb &&
            exitCode != 0 && ExplicitAdbOffline(stdout, stderr, endpoint))
            return new(action, ExecutionAndroidState.NotReady, null)
            { Interpretation = TargetCommandObservation.ExpectedOffline };
        if ((action is ExecutionAndroidAction.DeviceState or ExecutionAndroidAction.Foreground) &&
            (exitCode != 0 || !string.IsNullOrWhiteSpace(stderr)))
            return Unknown(action, HasOfflineLine(combined, endpoint) && !ExplicitAdbOffline(stdout, stderr, endpoint)
                ? TargetCommandObservation.Contradictory : TargetCommandObservation.Unverified);
        if (exitCode != 0 || action == ExecutionAndroidAction.Connect && ConnectFailed(combined) ||
            (action is ExecutionAndroidAction.StartApplication or ExecutionAndroidAction.StopApplication or ExecutionAndroidAction.Shutdown or
                ExecutionAndroidAction.LaunchDevice) && ExplicitEffectFailure(combined))
            return Complete(action, ExecutionAndroidState.Failed);
        if (action == ExecutionAndroidAction.Foreground)
        {
            var packages = Regex.Matches(stdout, @"(?:mCurrentFocus|mFocusedApp)[^\r\n]*?\b([A-Za-z][A-Za-z0-9_]*(?:\.[A-Za-z0-9_]+)+)/",
                RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)).Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal).ToArray();
            return packages.Length switch
            {
                1 => new(action, ExecutionAndroidState.Foreground, packages[0]) { Interpretation = TargetCommandObservation.Complete },
                > 1 => Unknown(action, TargetCommandObservation.Contradictory),
                _ => Unknown(action, TargetCommandObservation.Unverified)
            };
        }
        if (action == ExecutionAndroidAction.DeviceState)
        {
            if (driver == ExecutionAndroidDriver.GenericAdb) return stdout.Trim() switch
            {
                "device" => Complete(action, ExecutionAndroidState.Ready),
                "offline" => Complete(action, ExecutionAndroidState.NotReady),
                _ => Unknown(action, TargetCommandObservation.Unverified)
            };
            var state = MuMuState(stdout, index!, port!.Value);
            return state switch
            {
                { Process: true, Android: true } => Complete(action, ExecutionAndroidState.Ready),
                { Process: false, Android: null or false } => Complete(action, ExecutionAndroidState.NotReady),
                { Process: true, Android: false } => Complete(action, ExecutionAndroidState.Booting),
                _ => Unknown(action, TargetCommandObservation.Unverified)
            };
        }
        return Complete(action, action switch
        {
            ExecutionAndroidAction.Connect => ExecutionAndroidState.Connected,
            ExecutionAndroidAction.LaunchDevice => ExecutionAndroidState.LaunchRequested,
            ExecutionAndroidAction.StartApplication => ExecutionAndroidState.ApplicationStartRequested,
            ExecutionAndroidAction.StopApplication => ExecutionAndroidState.ApplicationStopRequested,
            ExecutionAndroidAction.Shutdown => ExecutionAndroidState.ShutdownRequested,
            _ => ExecutionAndroidState.Unknown
        });
    }

    private static (bool? Process, bool? Android)? MuMuState(string text, string index, int port)
    {
        if (!ObjectCandidate(text)) return null;
        try
        {
            using var parsed = StrictJson.Parse(System.Text.Encoding.UTF8.GetBytes(text));
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (root.TryGetProperty(index, out var child)) root = child;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("adb_port", out var actualPort) ||
                !actualPort.TryGetInt32(out var number) || number != port ||
                !root.TryGetProperty("is_process_started", out var process) || process.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
            bool? android = null;
            if (root.TryGetProperty("is_android_started", out var value))
            {
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
                android = value.GetBoolean();
            }
            return (process.GetBoolean(), android);
        }
        catch (JsonException) { return null; }
    }

    private static AndroidCommandResult Offline(ExecutionAndroidAction action) =>
        new(action, ExecutionAndroidState.Offline, null) { Interpretation = TargetCommandObservation.ExpectedOffline };
    private static AndroidCommandResult Complete(ExecutionAndroidAction action, ExecutionAndroidState state) =>
        new(action, state, null) { Interpretation = TargetCommandObservation.Complete };
    internal static AndroidCommandResult Unknown(ExecutionAndroidAction action,
        TargetCommandObservation interpretation) =>
        new(action, ExecutionAndroidState.Unknown, null) { Interpretation = interpretation };
    private static bool ExplicitAdbOffline(string stdout, string stderr, string endpoint)
    {
        var lines = Lines(stdout + "\n" + stderr);
        return lines.Length > 0 && lines.All(line => IsOfflineLine(line, endpoint));
    }

    private static bool HasOfflineLine(string text, string endpoint) => Lines(text).Any(line => IsOfflineLine(line, endpoint));

    private static bool IsOfflineLine(string line, string endpoint)
    {
        foreach (var prefix in new[] { "adb: error: ", "adb: ", "error: ", "" })
        {
            if (!line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            var value = line[prefix.Length..];
            if (value.Equals("device offline", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("no devices/emulators found", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("device '" + endpoint + "' not found", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("device \"" + endpoint + "\" not found", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    private static string[] Lines(string text) => text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static bool ExplicitEffectFailure(string text)
    {
        if (Lines(text).Any(line => Regex.IsMatch(line, @"^(?:error(?:\s+type\s+\d+)?\s*:|failure(?:\s*\[|\s*:)|failed(?:\s+to\b|\s*:)|exception\s+occurred\s+while\s+executing\b)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))) return true;
        if (!ObjectCandidate(text)) return false;
        try
        {
            using var document = StrictJson.Parse(System.Text.Encoding.UTF8.GetBytes(text));
            if (document.RootElement.ValueKind != JsonValueKind.Object) return false;
            foreach (var name in new[] { "code", "error_code", "errorCode" })
                if (document.RootElement.TryGetProperty(name, out var code) && code.TryGetInt64(out var number) && number != 0) return true;
            if (document.RootElement.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False) return true;
            return document.RootElement.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(error.GetString());
        }
        catch (JsonException) { return false; }
    }

    private static bool ObjectCandidate(string text)
    {
        foreach (var character in text)
        {
            if (character is ' ' or '\t' or '\r' or '\n') continue;
            return character == '{';
        }
        return false;
    }

    private static bool ConnectFailed(string text) => new[] { "cannot connect", "failed to connect", "unable to connect" }
        .Any(marker => text.Contains(marker, StringComparison.OrdinalIgnoreCase));
}
