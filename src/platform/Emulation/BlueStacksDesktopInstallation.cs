using System.Runtime.Versioning;
using System.Xml;
using Microsoft.Win32;
using NexusPipeline.Extensibility.Emulation;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Emulation;

[SupportedOSPlatform("windows")]
internal sealed record BlueStacksDesktopInstallation(string InstallRoot, string EngineRoot, string GuestRoot)
{
    internal const string Vendor = "BlueStacks";

    internal static BlueStacksDesktopInstallation? Read()
    {
        try
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var desktop = machine.OpenSubKey(@"SOFTWARE\BlueStacks_polar", writable: false);
            if (desktop?.GetValue("InstallDir") is not string install || desktop.GetValue("DataDir") is not string engine ||
                !Path.IsPathFullyQualified(install) || !Path.IsPathFullyQualified(engine)) return null;
            var profile = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!Path.IsPathFullyQualified(profile)) return null;
            return new(PhysicalPathPolicy.NormalizeWithoutLinks(Path.TrimEndingDirectorySeparator(install)),
                PhysicalPathPolicy.NormalizeWithoutLinks(Path.TrimEndingDirectorySeparator(engine)),
                PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(profile, "BlueStacks_polar", "instances")));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        { return null; }
    }

    internal bool Owns(string player, EmulatorSourceLease source) =>
        string.Equals(player, Path.Combine(InstallRoot, "HD-Player.exe"), StringComparison.OrdinalIgnoreCase) &&
        source.Product(player) is { ProductName: "BlueStacks Desktop", ProductMajorPart: 16 };

    internal EmulatorConfig[] Guests(EmulatorSourceLease source)
    {
        var indexPath = Path.Combine(EngineRoot, "Manager", "BstkGlobal.xml");
        if (!Directory.Exists(GuestRoot) || !File.Exists(indexPath)) return [];
        var index = source.Config(PhysicalPathPolicy.NormalizeWithoutLinks(indexPath), "Manager/BstkGlobal.xml");
        string? guest = null;
        using var bytes = new MemoryStream(index.Bytes.ToArray(), writable: false);
        using var entries = XmlReader.Create(bytes, new() { DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 2_097_152 });
        try
        {
            while (entries.Read())
            {
                if (entries.NodeType != XmlNodeType.Element || entries.LocalName != "MachineEntry" || entries.GetAttribute("src") is not { Length: > 0 } src)
                    continue;
                var machine = Path.GetFullPath(src, Path.GetDirectoryName(indexPath)!);
                var id = Path.GetFileNameWithoutExtension(machine);
                if (id.Length is < 1 or > 128 || id.Contains("..", StringComparison.Ordinal) || id[^1] == '.' ||
                    !id.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.')) continue;
                var expected = Path.Combine(GuestRoot, id, id + ".bstk");
                if (!string.Equals(machine, expected, StringComparison.OrdinalIgnoreCase) || !File.Exists(machine)) continue;
                _ = PhysicalPathPolicy.NormalizeWithoutLinks(machine);
                if (guest is not null) throw new EmulatorException("bluestacks_instance_ambiguous");
                guest = id;
            }
        }
        catch (XmlException) { throw new EmulatorException("bluestacks_machine_index_invalid"); }
        if (guest is null) return [];
        var config = Path.Combine(GuestRoot, guest + ".conf");
        return File.Exists(config) ? [source.Config(PhysicalPathPolicy.NormalizeWithoutLinks(config), Path.GetFileName(config))] : [];
    }
}
