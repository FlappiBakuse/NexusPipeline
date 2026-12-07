using System.Globalization;
using System.Text;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace NexusPipeline.Platform.Storage;

internal sealed class RuntimeLayout(RuntimeInstance instance)
{
    internal const int DataFormatVersion = 1;
    internal string Data => Path.Combine(instance.RuntimeRoot, "data");
    internal string Config => Path.Combine(Data, "config");
    internal string Judgements => Path.Combine(Data, "judgements");
    internal string Profiles => Path.Combine(Data, "profiles");
    internal string Backups => Path.Combine(Data, "backups");
    internal string HostLogs => Path.Combine(Data, "logs", "host");
    internal string RunLogs => Path.Combine(Data, "logs", "runs");
    internal string Screenshots => Path.Combine(Data, "screenshots");
    internal string State => Path.Combine(instance.RuntimeRoot, "state");
    internal string Database => Path.Combine(State, "nexus.db");
    internal string StateReceipt => Path.Combine(Data, ".state-receipt.json");
    internal string Temp => Path.Combine(instance.RuntimeRoot, "temp");
    internal string Downloads => Path.Combine(Temp, "downloads");
    internal string DesktopProfile => Path.Combine(instance.RuntimeRoot, "desktop-profile");

    internal bool HasUserState() => new[] { Config, Judgements, Profiles, Backups, RunLogs, Screenshots,
        Path.Combine(Data, "plugins"), Path.Combine(instance.RuntimeRoot, "extensions") }
        .Any(path => Directory.Exists(path) &&
            Directory.EnumerateFileSystemEntries(PhysicalPathPolicy.NormalizeWithoutLinks(path)).Any())
        || HasSecretFiles();

    private bool HasSecretFiles()
    {
        var path = PathGuard.Resolve(instance.RuntimeRoot, "secrets");
        return Directory.Exists(path) && Directory.EnumerateFiles(path, "*.dpapi")
            .Any(file => Guid.TryParseExact(Path.GetFileNameWithoutExtension(file), "D", out _));
    }

    internal void CreateUserDirectories(string? desktopProfile = null)
    {
        string[] directories = [Config, Judgements, Profiles,
            HostLogs, RunLogs, Screenshots,
            Path.Combine(Data, "plugins"), Backups, Path.Combine(instance.RuntimeRoot, "extensions"),
            Path.Combine(instance.RuntimeRoot, "secrets"), Temp, desktopProfile ?? DesktopProfile];
        foreach (var directory in directories) Directory.CreateDirectory(PhysicalPathPolicy.NormalizeWithoutLinks(directory));
    }
}

public sealed record RuntimeInstance(Guid InstanceId, string RuntimeRoot, DateTimeOffset CreatedAtUtc)
{
    internal const string DesktopProfileDirectory = "desktop-profile";
}

internal sealed class RuntimeDiagnosticLog(RuntimeInstance instance, bool maintenance)
{
    private static readonly object Gate = new();
    private static readonly UTF8Encoding Utf8 = new(false);
    private readonly string _directory = new RuntimeLayout(instance).HostLogs;
    private readonly string _prefix = maintenance ? "maintenance" : "host";

    internal void Append(ReadOnlySpan<char> text, bool newLine)
    {
        try
        {
            lock (Gate)
            {
                var date = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var path = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(_directory, $"{_prefix}-{date}.log"));
                Directory.CreateDirectory(_directory);
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, 65536);
                using var output = new StreamWriter(stream, Utf8);
                output.NewLine = "\n";
                if (newLine) output.WriteLine(text);
                else output.Write(text);
            }
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
    }
}

internal sealed class StartupProfile(string phase, string? extensionId) : IDisposable
{
    private static readonly AsyncLocal<StartupProfile?> Current = new();
    private readonly StartupProfile? _previous = Current.Value;
    private readonly long _started = Stopwatch.GetTimestamp();
    private readonly ConcurrentDictionary<string, (long Count, double Milliseconds)> _steps = new();
    internal static StartupProfile Begin(string phase, string? extensionId)
    {
        var profile = new StartupProfile(phase, extensionId);
        Current.Value = profile;
        return profile;
    }
    internal static Measurement Measure(string name) => new(Current.Value, name);
    internal readonly struct Measurement(StartupProfile? owner, string name) : IDisposable
    {
        private readonly long _started = owner is null ? 0 : Stopwatch.GetTimestamp();
        public void Dispose()
        {
            if (owner is null) return;
            var elapsed = Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
            owner._steps.AddOrUpdate(name, (1, elapsed), (_, prior) => (prior.Count + 1, prior.Milliseconds + elapsed));
        }
    }
    public void Dispose()
    {
        Current.Value = _previous;
        Console.Error.WriteLine(JsonSerializer.Serialize(new { kind = "startup.profile", phase, extensionId,
            elapsedMilliseconds = Stopwatch.GetElapsedTime(_started).TotalMilliseconds,
            steps = _steps.OrderBy(pair => pair.Key).Select(pair => new { name = pair.Key,
                count = pair.Value.Count, totalMilliseconds = pair.Value.Milliseconds }) }));
    }
}
