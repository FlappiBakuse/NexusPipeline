using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Platform.Media;

internal sealed record WindowCaptureRequest(
    [property: JsonRequired] string Format, [property: JsonRequired] int Version,
    [property: JsonRequired] Guid RequestId, [property: JsonRequired] Guid InstanceId,
    [property: JsonRequired] Guid AttemptId, [property: JsonRequired] KernelProcessIdentity Target,
    [property: JsonRequired] long WindowHandle)
{
    internal const string CurrentFormat = "nexus.media.window-capture-request";
    internal const int CurrentVersion = 1;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FrameCount { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CaptureMethod { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Preview { get; init; }
}

[SupportedOSPlatform("windows")]
public static class WindowCaptureWorker
{
    private const uint RedrawFrameFlags = 0x101;
    internal static ReadOnlySpan<byte> BatchPrefix => "NXSCAPB1"u8;
    internal static JsonSerializerOptions Options { get; } = new() {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public static async Task<int> RunAsync()
    {
        try
        {
            using var bytes = new MemoryStream();
            using (var input = Console.OpenStandardInput())
            {
                var buffer = new byte[4096];
                while (true)
                {
                    var count = await input.ReadAsync(buffer).ConfigureAwait(false);
                    if (count == 0) break;
                    if (bytes.Length + count > 32768) throw new IOException("capture_request_byte_limit");
                    bytes.Write(buffer, 0, count);
                }
            }
            using var parsed = StrictJson.Parse(bytes.ToArray());
            var request = parsed.RootElement.Deserialize<WindowCaptureRequest>(Options) ?? throw Invalid();
            if (!JsonElement.DeepEquals(parsed.RootElement, JsonSerializer.SerializeToElement(request, Options)) ||
                request.Format != WindowCaptureRequest.CurrentFormat || request.Version != WindowCaptureRequest.CurrentVersion ||
                request.FrameCount is not (null or >= 2 and <= 200) || request.RequestId == Guid.Empty ||
                request.InstanceId == Guid.Empty || request.AttemptId == Guid.Empty ||
                request.Preview && request.FrameCount is not null || string.IsNullOrEmpty(request.Target.ImagePath) ||
                request.Target.ProcessId <= 0 || request.WindowHandle <= 0 || request.CaptureMethod is not (null or "gdi" or "screenDc" or "framePool")) throw Invalid();
            var batch = request.FrameCount is not null;
            using var process = JobNative.OpenProcess(0x101000, false, request.Target.ProcessId);
            if (process.IsInvalid || JobNative.WaitForSingleObject(process, 0) != 258 ||
                ProcessIdentityReader.ReadKernel(process, request.Target.ProcessId) != request.Target)
                throw Invalid();
            var window = new IntPtr(request.WindowHandle);
            var dimensions = Dimensions(window, request.Target.ProcessId);
            using var bitmap = new WindowBitmap(dimensions.Width, dimensions.Height);
            using var output = Console.OpenStandardOutput();
            if (batch)
            {
                WriteBatch(output, request, process, window, bitmap, dimensions);
                output.Flush(); return 0;
            }
            bitmap.Capture(window, dimensions.Width, dimensions.Height, request.CaptureMethod ?? "printWindow");
            RequireWindow(request, process, window, dimensions);
            var prefix = new byte[32]; "NXSCAP01"u8.CopyTo(prefix); request.RequestId.TryWriteBytes(prefix.AsSpan(8, 16));
            var (width, height) = request.Preview ? PreviewDimensions(dimensions.Width, dimensions.Height) : dimensions;
            BinaryPrimitives.WriteInt32LittleEndian(prefix.AsSpan(24), width);
            BinaryPrimitives.WriteInt32LittleEndian(prefix.AsSpan(28), height); output.Write(prefix);
            if (height == dimensions.Height) PngScanlineEncoder.Write(output, width, height, bitmap.ReadRow);
            else bitmap.WriteScaledPng(output, dimensions.Width, dimensions.Height, width, height);
            output.Flush();
            RequireWindow(request, process, window, dimensions);
            return 0;
        }
        catch (Exception error) when (error is IOException or JsonException or ArgumentException or Win32Exception or UnauthorizedAccessException or COMException or OperationCanceledException)
        {
            Console.Error.WriteLine(error.Message is "capture_composition_unavailable" or "capture_window_offscreen" or "capture_window_occluded" or
                "capture_frame_pool_unavailable" or "capture_frame_pool_dimensions_invalid" or "capture_frame_pool_dimensions_changed" or
                "capture_frame_pool_window_changed" or "capture_frame_pool_client_unbound" or "capture_frame_pool_dpi_unavailable"
                ? error.Message : "capture_window_rejected");
            return 1;
        }
    }

    internal static (int Width, int Height) PreviewDimensions(int width, int height) =>
        height <= 360 ? (width, height) : (Math.Max(1, (int)Math.Round(width * 360.0 / height)), 360);

    private static void WriteBatch(Stream output, WindowCaptureRequest request, SafeKernelHandle process,
        IntPtr window, WindowBitmap bitmap,
        (int Width, int Height) dimensions)
    {
        var count = request.FrameCount ?? throw Invalid();
        using var frame = new BoundedFrameBuffer();
        long total = 0;
        for (var index = 0; index < count; index++)
        {
            RequireWindow(request, process, window, dimensions);
            // A synchronous redraw prevents successive PrintWindow calls from reusing the window's cached pixels.
            if (!RedrawWindow(window, IntPtr.Zero, IntPtr.Zero, RedrawFrameFlags))
                throw new IOException("capture_window_unavailable");
            RequireWindow(request, process, window, dimensions);
            bitmap.Capture(window, dimensions.Width, dimensions.Height, request.CaptureMethod ?? "printWindow");
            RequireWindow(request, process, window, dimensions);
            frame.SetLength(0); frame.Position = 0;
            PngScanlineEncoder.Write(frame, dimensions.Width, dimensions.Height, bitmap.ReadRow);
            total = checked(total + frame.Length);
            if (total > 67_108_864) throw new IOException("capture_batch_byte_limit");
            var header = new byte[40]; BatchPrefix.CopyTo(header);
            request.RequestId.TryWriteBytes(header.AsSpan(8, 16));
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(24), index);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(28), dimensions.Width);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(32), dimensions.Height);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(36), checked((int)frame.Length));
            output.Write(header); output.Write(frame.GetBuffer().AsSpan(0, checked((int)frame.Length)));
        }
        RequireWindow(request, process, window, dimensions);
    }

    private static void RequireWindow(WindowCaptureRequest request, SafeKernelHandle process,
        IntPtr window, (int Width, int Height) dimensions)
    {
        if (dimensions != Dimensions(window, request.Target.ProcessId) || JobNative.WaitForSingleObject(process, 0) != 258 ||
            ProcessIdentityReader.ReadKernel(process, request.Target.ProcessId) != request.Target) throw Invalid();
    }

    internal sealed class BoundedFrameBuffer : MemoryStream
    {
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Length + buffer.Length > 8_388_608) throw new IOException("capture_frame_byte_limit");
            base.Write(buffer);
        }
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count > 8_388_608 - Length) throw new IOException("capture_frame_byte_limit");
            base.Write(buffer, offset, count);
        }
        public override void WriteByte(byte value)
        {
            if (Length >= 8_388_608) throw new IOException("capture_frame_byte_limit");
            base.WriteByte(value);
        }
    }

    internal static (int Width, int Height) Dimensions(IntPtr window, int processId)
    {
        if (!IsWindowVisible(window) || IsIconic(window) || GetAncestor(window, 2) != window ||
            GetWindowThreadProcessId(window, out var owner) == 0 || owner != processId || !GetClientRect(window, out var rect)) throw Invalid();
        var width = checked(rect.Right - rect.Left); var height = checked(rect.Bottom - rect.Top);
        if (width is < 1 or > 8192 || height is < 1 or > 8192 || (long)width * height > 33554432) throw Invalid();
        return (width, height);
    }

    private static IOException Invalid() => new("capture_window_identity_unbound");

    private sealed class WindowBitmap : IDisposable
    {
        internal IntPtr Context { get; }
        private readonly IntPtr _bitmap, _previous, _bits;
        private readonly int _stride;
        internal WindowBitmap(int width, int height)
        {
            _stride = checked(width * 4); Context = CreateCompatibleDC(IntPtr.Zero);
            if (Context == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastPInvokeError());
            try
            {
                var header = new BitmapHeader { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32,
                    SizeImage = checked((uint)(_stride * height)) };
                _bitmap = CreateDIBSection(Context, ref header, 0, out _bits, IntPtr.Zero, 0);
                if (_bitmap == IntPtr.Zero || _bits == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastPInvokeError());
                _previous = SelectObject(Context, _bitmap);
                if (_previous == IntPtr.Zero || _previous == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
            catch { Dispose(); throw; }
        }
        internal void Capture(IntPtr window, int width, int height, string method)
        {
            if (method != "framePool") { WindowCaptureMethods.Capture(window, Context, width, height, method); return; }
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621)) throw new IOException("capture_frame_pool_unavailable");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var pixels = FramePoolCapture.CaptureClientAsync(window, width, height, deadline.Token).GetAwaiter().GetResult();
            if (pixels.Length != checked(_stride * height)) throw new IOException("capture_frame_pool_dimensions_changed");
            Marshal.Copy(pixels, 0, _bits, pixels.Length);
        }
        internal void ReadRow(int y, byte[] destination) => Marshal.Copy(IntPtr.Add(_bits, checked(y * _stride)), destination, 0, _stride);
        internal void WriteScaledPng(Stream output, int sourceWidth, int sourceHeight, int width, int height)
        {
            var row = new byte[_stride];
            var columns = Enumerable.Range(0, width).Select(column => (2 * column + 1) * sourceWidth / (2 * width) * 4).ToArray();
            PngScanlineEncoder.Write(output, width, height, (y, destination) =>
            {
                ReadRow((2 * y + 1) * sourceHeight / (2 * height), row);
                for (var x = 0; x < width; x++)
                    row.AsSpan(columns[x], 4).CopyTo(destination.AsSpan(x * 4, 4));
            });
        }
        public void Dispose()
        {
            if (_previous != IntPtr.Zero && _previous != new IntPtr(-1)) SelectObject(Context, _previous);
            if (_bitmap != IntPtr.Zero) DeleteObject(_bitmap);
            if (Context != IntPtr.Zero) DeleteDC(Context);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { internal int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapHeader
    {
        internal uint Size; internal int Width, Height; internal ushort Planes, BitCount;
        internal uint Compression, SizeImage; internal int XPelsPerMeter, YPelsPerMeter; internal uint ClrUsed, ClrImportant;
    }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool RedrawWindow(
        IntPtr window, IntPtr rectangle, IntPtr update, uint flags);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr window);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsIconic(IntPtr window);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(IntPtr window, out Rect rect);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateCompatibleDC(IntPtr device);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateDIBSection(IntPtr device, ref BitmapHeader bitmap, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr SelectObject(IntPtr device, IntPtr item);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(IntPtr item);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteDC(IntPtr device);
}
