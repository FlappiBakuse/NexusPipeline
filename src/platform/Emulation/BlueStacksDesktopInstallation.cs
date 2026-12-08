using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Xml;
using Microsoft.Win32;
using NexusPipeline.Extensibility.Emulation;
using NexusPipeline.Platform.Networking;
using NexusPipeline.Platform.Processes;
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
            if (!File.Exists(Path.Combine(engine, "Manager", "BstkGlobal.xml"))) engine = Path.Combine(engine, "Engine");
            return new(PhysicalPathPolicy.NormalizeWithoutLinks(Path.TrimEndingDirectorySeparator(install)),
                PhysicalPathPolicy.NormalizeWithoutLinks(Path.TrimEndingDirectorySeparator(engine)),
                PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(profile, "BlueStacks_polar", "instances")));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        { return null; }
    }

    internal bool Owns(string player, EmulatorInventoryFiles source) =>
        string.Equals(player, Path.Combine(InstallRoot, "HD-Player.exe"), StringComparison.OrdinalIgnoreCase) &&
        source.Product(player) is { ProductName: "BlueStacks Desktop", ProductMajorPart: 16 };

    internal EmulatorConfig[] Guests(EmulatorInventoryFiles source)
    {
        var indexPath = Path.Combine(EngineRoot, "Manager", "BstkGlobal.xml");
        if (!Directory.Exists(GuestRoot) || !File.Exists(indexPath)) return [];
        var index = source.Config(PhysicalPathPolicy.NormalizeWithoutLinks(indexPath), "Manager/BstkGlobal.xml");
        var guests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var configurations = new List<EmulatorConfig>();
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
                if (!guests.Add(id)) throw new EmulatorException("bluestacks_instance_ambiguous");
                if (guests.Count > 4096) throw new EmulatorException("emulator_config_count_limit");
                var relative = id + "/" + id + ".conf";
                var config = Path.Combine(GuestRoot, relative);
                if (!File.Exists(config))
                {
                    relative = id + ".conf";
                    config = Path.Combine(GuestRoot, relative);
                }
                if (File.Exists(config)) configurations.Add(source.Config(PhysicalPathPolicy.NormalizeWithoutLinks(config), relative));
            }
        }
        catch (XmlException) { throw new EmulatorException("bluestacks_machine_index_invalid"); }
        return configurations.OrderBy(value => value.RelativePath, StringComparer.Ordinal).ToArray();
    }
}

internal sealed record BlueStacksAttachProcess(int ProcessId, DateTime CreatedAtUtc);

[SupportedOSPlatform("windows")]
internal static class BlueStacksDesktopAttachment
{
    internal static BlueStacksAttachProcess? Read(EmulatorTarget target)
    {
        if (target.Installation.Vendor != BlueStacksDesktopInstallation.Vendor) return null;
        const string prefix = "127.0.0.1:";
        if (!target.Endpoint.StartsWith(prefix, StringComparison.Ordinal) ||
            !int.TryParse(target.Endpoint.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ||
            port is < 1 or > 65535) throw new IOException("emulator_desktop_endpoint_invalid");

        var listener = LoopbackTcpPeer.ObserveListener(port);
        if (listener is not { Status: TcpOwnerStatus.Matched, ProcessId: { } pid })
            throw new IOException("emulator_desktop_not_running");
        try
        {
            using var handle = JobNative.OpenProcess(0x1000, false, pid);
            if (handle.IsInvalid) throw new IOException("emulator_desktop_listener_unbound");
            var process = ProcessIdentityReader.ReadMetadata(handle, pid);
            using var user = WindowsIdentity.GetCurrent();
            using var player = Process.GetProcessById(pid);
            using var current = Process.GetCurrentProcess();
            if (process.UserSid != user.User?.Value || player.SessionId != current.SessionId ||
                !string.Equals(PhysicalPathPolicy.NormalizeWithoutLinks(process.ImagePath), target.Installation.Control.Path,
                    StringComparison.OrdinalIgnoreCase) || LoopbackTcpPeer.ObserveListener(port) != listener)
                throw new IOException("emulator_desktop_listener_unbound");
            return new(pid, process.CreatedAtUtc);
        }
        catch (Exception error) when (error is Win32Exception or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        { throw new IOException("emulator_desktop_listener_unbound", error); }
    }
}
