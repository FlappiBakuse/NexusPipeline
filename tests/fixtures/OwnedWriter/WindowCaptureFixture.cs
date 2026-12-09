using System.Runtime.InteropServices;

internal static class WindowCaptureFixture
{
    private static readonly WindowProcedure Procedure = Dispatch;

    internal static int Run(string[] args)
    {
        if (args is not [_] && args is not [_, "static-frame" or "retry-static-frame" or "wide-frame"]) return 2;
        var report = args is [var path, "retry-static-frame"] ? path + "." + Environment.ProcessId : args[0];
        OwnedFixtureEvidence.RequirePath(report);
        var name = "NexusCaptureFixture-" + Guid.NewGuid().ToString("N");
        var module = GetModuleHandleW(null);
        var registration = new WindowClass { Size = (uint)Marshal.SizeOf<WindowClass>(), Procedure = Procedure,
            Instance = module, ClassName = name, Background = new IntPtr(6) };
        if (RegisterClassExW(ref registration) == 0) return 3;
        const uint style = 0x00cf0000;
        var bounds = new Rect { Right = 640, Bottom = args is [_, "wide-frame"] ? 360 : 480 };
        if (!AdjustWindowRect(ref bounds, style, false, 0)) return 4;
        var window = CreateWindowExW(0, name, "NexusPipeline owned capture fixture", style,
            40, 40, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top,
            IntPtr.Zero, IntPtr.Zero, module, IntPtr.Zero);
        if (window == IntPtr.Zero) return 4;
        ShowWindow(window, 4); UpdateWindow(window);
        GetClientRect(window, out var client);
        OwnedFixtureEvidence.WriteReport(report, new { status = "windowReady", processId = Environment.ProcessId,
            windowHandle = window.ToInt64(), width = client.Right, height = client.Bottom });
        while (GetMessageW(out var message, IntPtr.Zero, 0, 0) > 0)
        { TranslateMessage(ref message); DispatchMessageW(ref message); }
        return 0;
    }

    private static IntPtr Dispatch(IntPtr window, uint message, IntPtr wparam, IntPtr lparam)
    {
        if (message is 0x317 or 0x318)
        {
            Paint(window, wparam);
            return IntPtr.Zero;
        }
        if (message == 0xf)
        {
            var paint = new PaintState { Reserved = new byte[32] };
            var device = BeginPaint(window, ref paint);
            try { Paint(window, device); }
            finally { EndPaint(window, ref paint); }
            return IntPtr.Zero;
        }
        if (message == 2) { PostQuitMessage(0); return IntPtr.Zero; }
        return DefWindowProcW(window, message, wparam, lparam);
    }

    private static void Paint(IntPtr window, IntPtr device)
    {
        GetClientRect(window, out var client);
        var red = CreateSolidBrush(0x000000ffu);
        var blue = CreateSolidBrush(0x00ff0000u);
        try
        {
            FillRect(device, ref client, red);
            client.Right /= 2; FillRect(device, ref client, blue);
        }
        finally { DeleteObject(red); DeleteObject(blue); }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)] private delegate IntPtr WindowProcedure(IntPtr hwnd, uint message, IntPtr wparam, IntPtr lparam);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WindowClass
    {
        internal uint Size, Style; internal WindowProcedure Procedure; internal int ClassExtra, WindowExtra;
        internal IntPtr Instance, Icon, Cursor, Background; internal string? MenuName; internal string ClassName; internal IntPtr SmallIcon;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { internal int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { internal int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Message
    { internal IntPtr Window; internal uint Id; internal UIntPtr Wparam; internal IntPtr Lparam; internal uint Time; internal Point Point; internal uint Private; }
    [StructLayout(LayoutKind.Sequential)] private struct PaintState
    {
        internal IntPtr Device; [MarshalAs(UnmanagedType.Bool)] internal bool Erase; internal Rect Paint;
        [MarshalAs(UnmanagedType.Bool)] internal bool Restore; [MarshalAs(UnmanagedType.Bool)] internal bool IncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] internal byte[] Reserved;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandleW(string? module);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassExW(ref WindowClass windowClass);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowExW(uint extended, string className,
        string title, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll", EntryPoint = "AdjustWindowRectEx")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AdjustWindowRect(
        ref Rect rectangle, uint style, [MarshalAs(UnmanagedType.Bool)] bool menu, uint extended);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShowWindow(IntPtr window, int command);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UpdateWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern int GetMessageW(out Message message, IntPtr window, uint first, uint last);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessageW(ref Message message);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProcW(IntPtr window, uint message, IntPtr wparam, IntPtr lparam);
    [DllImport("user32.dll")] private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetClientRect(IntPtr window, out Rect rectangle);
    [DllImport("user32.dll")] private static extern int FillRect(IntPtr device, ref Rect rectangle, IntPtr brush);
    [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr window, ref PaintState paint);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EndPaint(IntPtr window, ref PaintState paint);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(uint color);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DeleteObject(IntPtr item);
}
