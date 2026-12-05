using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Security.Principal;
using NexusPipeline.Extensibility.Emulation;
using NexusPipeline.Platform.Networking;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Emulation;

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
