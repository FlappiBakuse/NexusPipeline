using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Security;

[SupportedOSPlatform("windows")]
internal static class WindowsDataProtection
{
    internal static byte[] Transform(byte[] input, byte[] entropy, bool protect, int maximumOutputBytes)
    {
        if (maximumOutputBytes is < 1 or > 5 * 1024 * 1024) throw new ArgumentOutOfRangeException(nameof(maximumOutputBytes));
        var data = Allocate(input);
        var context = default(DataBlob);
        var output = default(DataBlob);
        try
        {
            context = Allocate(entropy);
            var success = protect
                ? CryptProtectData(ref data, nint.Zero, ref context, nint.Zero, nint.Zero, 1, out output)
                : CryptUnprotectData(ref data, nint.Zero, ref context, nint.Zero, nint.Zero, 1, out output);
            if (!success) throw new IOException("secret_unavailable", new Win32Exception(Marshal.GetLastPInvokeError()));
            if (output.Data == 0 || output.Size == 0 || output.Size > maximumOutputBytes) throw new IOException("secret_protection_output_invalid");
            var result = new byte[checked((int)output.Size)];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            Free(data, local: false, clear: protect);
            Free(context, local: false, clear: false);
            Free(output, local: true, clear: !protect);
        }
    }

    private static DataBlob Allocate(byte[] data)
    {
        var pointer = Marshal.AllocHGlobal(data.Length);
        try
        {
            Marshal.Copy(data, 0, pointer, data.Length);
            return new DataBlob { Size = checked((uint)data.Length), Data = pointer };
        }
        catch { Marshal.FreeHGlobal(pointer); throw; }
    }

    private static void Free(DataBlob blob, bool local, bool clear)
    {
        if (blob.Data == 0) return;
        try
        {
            if (!clear) return;
            var zeros = new byte[4096];
            for (long offset = 0; offset < blob.Size; offset += zeros.Length)
                Marshal.Copy(zeros, 0, blob.Data + checked((int)offset), checked((int)Math.Min(zeros.Length, blob.Size - offset)));
        }
        finally
        {
            if (local) LocalFree(blob.Data);
            else Marshal.FreeHGlobal(blob.Data);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { internal uint Size; internal nint Data; }
    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, nint description, ref DataBlob entropy,
        nint reserved, nint prompt, uint flags, out DataBlob output);
    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, nint description, ref DataBlob entropy,
        nint reserved, nint prompt, uint flags, out DataBlob output);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}

[SupportedOSPlatform("windows")]
internal static class WindowsSecretDirectory
{
    internal static void Initialize(RuntimeInstance instance) => Protect(Path.Combine(instance.RuntimeRoot, "secrets"));

    internal static void Protect(string directory)
    {
        var path = PhysicalPathPolicy.NormalizeWithoutLinks(directory);
        Directory.CreateDirectory(path);
        using var held = StableDirectoryLease.Acquire(path);
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new IOException("secret_directory_user_unavailable");
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { user, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(path).SetAccessControl(security);
    }
}
