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
        Path.Combine(Data, "plugins"), Path.Combine(instance.RuntimeRoot, "extensions"),
        Path.Combine(instance.RuntimeRoot, "secrets", "payloads") }
        .Any(path => Directory.Exists(path) &&
            Directory.EnumerateFileSystemEntries(PhysicalPathPolicy.NormalizeWithoutLinks(path)).Any())
        || File.Exists(Path.Combine(instance.RuntimeRoot, "secrets", "bindings.json"));

    internal void CreateUserDirectories()
    {
        string[] directories = [Config, Judgements, Profiles,
            HostLogs, RunLogs, Screenshots,
            Path.Combine(Data, "plugins"), Backups, Path.Combine(instance.RuntimeRoot, "extensions"),
            Path.Combine(instance.RuntimeRoot, "secrets"), Temp, DesktopProfile];
        foreach (var directory in directories) Directory.CreateDirectory(PhysicalPathPolicy.NormalizeWithoutLinks(directory));
    }
}
