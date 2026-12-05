using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Media;

[SupportedOSPlatform("windows")]
internal static class ExecutableIcon
{
    private const int Size = 48;
    private const int MaximumPngBytes = 256 * 1024;

    internal static byte[]? Read(string declaredRoot, string relative)
    {
        try
        {
            PhysicalPathPolicy.ValidateRelativePath(relative);
            if (!Path.GetExtension(relative).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return null;
            var root = PhysicalPathPolicy.NormalizeWithoutLinks(declaredRoot);
            var path = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(root, relative));
            var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
            if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
                !File.Exists(path)) return null;
            return ReadHeld(root, path, relative);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or
            BadImageFormatException or EntryPointNotFoundException)
        { return null; }
    }

    private static byte[]? ReadHeld(string root, string path, string relative)
    {
        var directories = new List<PhysicalDirectoryHandle> { PhysicalDirectoryHandle.Open(root, null) };
        try
        {
            var components = relative.Split('/');
            foreach (var component in components[..^1]) directories.Add(directories[^1].AcquireDirectory(component));
            using var input = PhysicalObjectIdentity.OpenContentRead(path);
            using var selected = directories[^1].OpenReadFile(components[^1]);
            var identity = PhysicalObjectIdentity.Read(input.SafeFileHandle);
            if (PhysicalObjectIdentity.Read(selected) != identity) return null;
            using var pe = new PEReader(input, PEStreamOptions.LeaveOpen);
            if (pe.PEHeaders.PEHeader is not { ResourceTableDirectory.Size: > 0 }) return null;
            var count = PrivateExtractIcons(PhysicalPathPolicy.NativePath(path), 0, Size, Size, out var icon, IntPtr.Zero, 1, 0);
            if (icon == IntPtr.Zero) return null;
            try
            {
                if (count != 1 || PhysicalObjectIdentity.Read(path) != identity) return null;
                return Encode(icon);
            }
            finally { _ = DestroyIcon(icon); }
        }
        finally { for (var index = directories.Count - 1; index >= 0; index--) directories[index].Dispose(); }
    }

    private static byte[]? Encode(IntPtr icon)
    {
        var dc = CreateCompatibleDC(IntPtr.Zero);
        if (dc == IntPtr.Zero) return null;
        try
        {
            var header = new BitmapHeader { Bytes = 40, Width = Size, Height = -Size, Planes = 1, BitsPerPixel = 32 };
            var bitmap = CreateDIBSection(dc, ref header, 0, out var pixels, IntPtr.Zero, 0);
            if (bitmap == IntPtr.Zero) return null;
            try
            {
                var original = SelectObject(dc, bitmap);
                if (original == IntPtr.Zero || original == new IntPtr(-1)) return null;
                try { return Render(dc, pixels, icon); }
                finally { _ = SelectObject(dc, original); }
            }
            finally { _ = DeleteObject(bitmap); }
        }
        finally { _ = DeleteDC(dc); }
    }

    private static byte[]? Render(IntPtr dc, IntPtr pixels, IntPtr icon)
    {
        var black = new byte[Size * Size * 4];
        var white = new byte[black.Length];
        if (!Draw(black, 0) || !Draw(white, 255)) return null;
        // Two backgrounds recover transparency for both alpha-blended icons and legacy AND masks.
        for (var offset = 0; offset < black.Length; offset += 4)
        {
            var alpha = 255 - Math.Clamp(white[offset] - black[offset], 0, 255);
            black[offset + 3] = (byte)alpha;
            for (var channel = offset; channel < offset + 3; channel++)
                black[channel] = alpha == 0 ? (byte)0 : (byte)Math.Min(255, (black[channel] * 255 + alpha / 2) / alpha);
        }
        using var output = new MemoryStream();
        PngScanlineEncoder.Write(output, Size, Size,
            (row, destination) => black.AsSpan(row * Size * 4, Size * 4).CopyTo(destination), alpha: true);
        return output.Length <= MaximumPngBytes ? output.ToArray() : null;

        bool Draw(byte[] target, byte background)
        {
            Array.Fill(target, background);
            Marshal.Copy(target, 0, pixels, target.Length);
            if (!DrawIconEx(dc, 0, 0, icon, Size, Size, 0, IntPtr.Zero, 3) || !GdiFlush()) return false;
            Marshal.Copy(pixels, target, 0, target.Length);
            return true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        internal uint Bytes;
        internal int Width, Height;
        internal ushort Planes, BitsPerPixel;
        private uint _compression, _imageSize;
        private int _xPixelsPerMeter, _yPixelsPerMeter;
        private uint _colorsUsed, _importantColors;
    }

    [DllImport("user32.dll", EntryPoint = "PrivateExtractIconsW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PrivateExtractIcons(string path, int index, int width, int height,
        out IntPtr icon, IntPtr resourceId, uint count, uint flags);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")]
    private static extern bool DrawIconEx(IntPtr dc, int x, int y, IntPtr icon, int width, int height, uint step, IntPtr brush, uint flags);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapHeader header, uint usage, out IntPtr pixels, IntPtr section, uint offset);
    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr dc, IntPtr resource);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr resource);
    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")]
    private static extern bool GdiFlush();
}
