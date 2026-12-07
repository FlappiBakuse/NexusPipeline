using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Emulation;

[SupportedOSPlatform("windows")]
internal static class EmulatorVendorInstallation
{
    internal const string MuMuVendor = "MuMu";
    private const uint NoUi = 2;
    private const uint VerifyFile = 1;
    private const uint OpenTrustState = 1;
    private const uint CloseTrustState = 2;
    private const uint OfflineTrust = 0x1010;
    private const string NetEase = "NetEase (Hangzhou) Network Co., Ltd";
    private const string LdPlayer = "JUST OKAY LIMITED";
    private const string BlueStacks = "Now.gg, INC";
    private static readonly Guid Authenticode = new("00aac56b-cd44-11d0-8cc2-00c04fc295ee");

    internal static string? AdbPath(string vendor, string root) => vendor.ToLowerInvariant() switch
    {
        "mumu" => Path.Combine(root, "nx_main", "adb.exe"),
        "ldplayer" => Path.Combine(root, "adb.exe"),
        "bluestacks" => Path.Combine(root, "HD-Adb.exe"),
        _ => null
    };

    internal static bool OwnsControl(string vendor, string root, string control, EmulatorInventoryFiles source,
        BlueStacksDesktopInstallation? desktop)
    {
        if (vendor == MuMuVendor)
            return SamePath(control, Path.Combine(root, "nx_main", "MuMuManager.exe")) &&
                Directory.Exists(Path.Combine(root, "vms")) && Signed(control, source, NetEase) &&
                Signed(PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(root, "nx_main", "MuMuNxMain.exe")), source, NetEase);
        if (vendor == "LdPlayer")
        {
            var player = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(root, "dnplayer.exe"));
            return SamePath(control, Path.Combine(root, "ldconsole.exe")) &&
                source.Product(player) is { ProductMajorPart: 14, OriginalFilename: "dnplayer.exe" } &&
                Signed(player, source, LdPlayer) && Signed(control, source, LdPlayer);
        }
        return vendor == BlueStacksDesktopInstallation.Vendor && desktop?.Owns(control, source) == true &&
            Signed(control, source, BlueStacks);
    }

    internal static bool OwnsAdb(string vendor, string root, string path, EmulatorInventoryFiles source) =>
        SamePath(path, AdbPath(vendor, root)) &&
        (vendor == BlueStacksDesktopInstallation.Vendor ? Signed(path, source, BlueStacks) : Signed(path, source, "Google LLC"));

    private static bool SamePath(string path, string? expected) => StringComparer.OrdinalIgnoreCase.Equals(path, expected);

    private static bool Signed(string path, EmulatorInventoryFiles source, string publisher)
    {
        // Product holds the image handles until the inventory scope closes.
        if (source.Product(path) is null) return false;
        var file = new TrustFile { Size = (uint)Marshal.SizeOf<TrustFile>(), Path = Marshal.StringToCoTaskMemUni(path) };
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<TrustFile>());
        var data = new TrustData { Size = (uint)Marshal.SizeOf<TrustData>(), UiChoice = NoUi, UnionChoice = VerifyFile,
            File = pointer, StateAction = OpenTrustState, Flags = OfflineTrust };
        var action = Authenticode;
        try
        {
            Marshal.StructureToPtr(file, pointer, false);
            if (WinVerifyTrust(new IntPtr(-1), ref action, ref data) != 0 || data.StateData == IntPtr.Zero) return false;
            return HasPublisher(data.StateData, publisher);
        }
        finally
        {
            if (data.StateData != IntPtr.Zero)
            {
                data.StateAction = CloseTrustState;
                _ = WinVerifyTrust(new IntPtr(-1), ref action, ref data);
            }
            Marshal.FreeHGlobal(pointer);
            Marshal.FreeCoTaskMem(file.Path);
        }
    }

    private static bool HasPublisher(IntPtr state, string publisher)
    {
        var provider = WTHelperProvDataFromStateData(state);
        var signer = provider == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvSignerFromChain(provider, 0, false, 0);
        var leaf = signer == IntPtr.Zero ? IntPtr.Zero : WTHelperGetProvCertFromChain(signer, 0);
        if (leaf == IntPtr.Zero) return false;
        var contextPointer = Marshal.PtrToStructure<TrustCertificate>(leaf).Context;
        if (contextPointer == IntPtr.Zero) return false;
        var context = Marshal.PtrToStructure<CertificateContext>(contextPointer);
        if (context.Encoded == IntPtr.Zero || context.Length is 0 or > 65536) return false;
        var bytes = new byte[context.Length];
        Marshal.Copy(context.Encoded, bytes, 0, bytes.Length);
        try
        {
            using var certificate = X509CertificateLoader.LoadCertificate(bytes);
            return StringComparer.OrdinalIgnoreCase.Equals(certificate.GetNameInfo(X509NameType.SimpleName, false), publisher);
        }
        catch (CryptographicException) { return false; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustCertificate
    {
        internal uint Size;
        internal IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CertificateContext
    {
        internal uint Encoding;
        internal IntPtr Encoded;
        internal uint Length;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustFile
    {
        internal uint Size;
        internal IntPtr Path, FileHandle, KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData
    {
        internal uint Size;
        internal IntPtr PolicyCallbackData, SipClientData;
        internal uint UiChoice, RevocationChecks, UnionChoice;
        internal IntPtr File;
        internal uint StateAction;
        internal IntPtr StateData, UrlReference;
        internal uint Flags, UiContext;
        internal IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern int WinVerifyTrust(IntPtr window, ref Guid action, ref TrustData data);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperProvDataFromStateData(IntPtr state);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvSignerFromChain(IntPtr provider, uint signer,
        [MarshalAs(UnmanagedType.Bool)] bool counterSigner, uint counterSignerIndex);

    [DllImport("wintrust.dll", ExactSpelling = true)]
    private static extern IntPtr WTHelperGetProvCertFromChain(IntPtr signer, uint certificate);
}
