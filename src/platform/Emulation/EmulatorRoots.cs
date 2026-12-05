using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;
using NexusPipeline.Core.Automation;
using NexusPipeline.Extensibility.Emulation;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Emulation;

internal sealed record EmulatorRoot(Guid Id, string Name, string Path, bool IsDeclared);

[SupportedOSPlatform("windows")]
internal static class EmulatorRoots
{
    internal static IReadOnlyList<EmulatorRoot> Read(IReadOnlyList<AutomationRoot> selected,
        Func<IEnumerable<string>>? registry, string? sharedDataRoot, IReadOnlyList<EmulatorLayout>? layouts,
        BlueStacksDesktopInstallation? desktop)
    {
        var result = new Dictionary<string, EmulatorRoot>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in selected)
        {
            var path = PhysicalPathPolicy.NormalizeWithoutLinks(root.Path);
            if (!Directory.Exists(path)) throw new IOException("emulator_root_missing");
            result[path] = new(root.Id, root.Name, path, true);
        }
        var automatic = (registry ?? (() => RegistryRoots(layouts ?? [])))()
            .Append(sharedDataRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData));
        if (desktop is not null) automatic = automatic.Concat([desktop.InstallRoot, desktop.EngineRoot, desktop.GuestRoot]);
        foreach (var candidate in automatic)
        {
            try
            {
                if (!Path.IsPathFullyQualified(candidate)) continue;
                var path = PhysicalPathPolicy.NormalizeWithoutLinks(candidate);
                if (!Directory.Exists(path) || Path.GetDirectoryName(path) is null || result.ContainsKey(path)) continue;
                var identity = PhysicalObjectIdentity.Read(path);
                var id = new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("nexus.emulator.root/1\n" + path + "\n" + identity))[..16]);
                result.Add(path, new(id, Path.GetFileName(path), path, false));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        if (result.Count > 32) throw new IOException("emulator_root_limit");
        return result.Values.OrderBy(value => value.Path, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static IEnumerable<string> RegistryRoots(IReadOnlyList<EmulatorLayout> layouts)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var keys = from hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser }
                   from view in new[] { RegistryView.Registry64, RegistryView.Registry32 }
                   select (hive, view);
        foreach (var (hive, view) in keys)
            {
                try
                {
                    using var baseKey = RegistryKey.OpenBaseKey(hive, view);
                    using var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall", writable: false);
                    if (uninstall is null) continue;
                    foreach (var name in uninstall.GetSubKeyNames())
                    {
                        using var entry = uninstall.OpenSubKey(name, writable: false);
                        var label = name + " " + entry?.GetValue("DisplayName");
                        var matching = layouts.Where(layout => layout.Vendor != BlueStacksDesktopInstallation.Vendor &&
                            layout.InstallHints.Any(value => label.Contains(value, StringComparison.OrdinalIgnoreCase))).ToArray();
                        if (entry is null || matching.Length == 0) continue;
                        if (entry.GetValue("InstallLocation") is string path && !string.IsNullOrWhiteSpace(path)) result.Add(path);
                        else if (matching.Any(layout => layout.Vendor.Equals("LdPlayer", StringComparison.OrdinalIgnoreCase)) &&
                                 entry.GetValue("DisplayIcon") is string icon &&
                                 DisplayIconRoot(icon, ["dnplayer.exe"]) is { } directory)
                            result.Add(directory);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
        return result;
    }

    internal static string? DisplayIconRoot(string value, IEnumerable<string> names)
    {
        var path = value.Trim();
        var separator = path.LastIndexOf(',');
        if (separator >= 0 && int.TryParse(path.AsSpan(separator + 1), System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out _))
            path = path[..separator].TrimEnd();
        if (path.Length >= 2 && path[0] == '"' && path[^1] == '"') path = path[1..^1];
        if (path.Any(char.IsControl) || path.Contains('"') || !Path.IsPathFullyQualified(path) ||
            !names.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase) || !File.Exists(path)) return null;
        return Path.GetDirectoryName(path);
    }
}
