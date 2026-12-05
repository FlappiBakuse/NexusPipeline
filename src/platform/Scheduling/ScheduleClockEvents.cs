using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Scheduling;

[SupportedOSPlatform("windows")]
internal sealed class ScheduleClockEvents : IDisposable
{
    private readonly TaskCompletionSource<IntPtr> _window = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _thread;
    private readonly WindowProcedure _procedure;
    private int _suspended;
    private long _resumeVersion;
    private long _clockVersion;
    internal ChangeSignal Changed { get; } = new();
    internal bool IsSuspended => Volatile.Read(ref _suspended) != 0;
    internal long ResumeVersion => Interlocked.Read(ref _resumeVersion);
    internal long ClockVersion => Interlocked.Read(ref _clockVersion);

    internal ScheduleClockEvents()
    {
        _procedure = Receive;
        _thread = new Thread(Run) { IsBackground = true, Name = "Nexus schedule clock events" };
        _thread.Start();
    }

    private void Run()
    {
        // A hidden top-level window receives system broadcasts including time and time zone changes.
        var window = CreateWindowExW(0x80, "STATIC", "", 0x80000000, 0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
        if (window == IntPtr.Zero)
        {
            _window.TrySetException(new Win32Exception(Marshal.GetLastPInvokeError()));
            return;
        }
        Marshal.SetLastPInvokeError(0);
        if (SetWindowLongPtrW(window, -4, Marshal.GetFunctionPointerForDelegate(_procedure)) == IntPtr.Zero &&
            Marshal.GetLastPInvokeError() != 0)
        {
            _window.TrySetException(new Win32Exception(Marshal.GetLastPInvokeError()));
            _ = DestroyWindow(window);
            return;
        }
        _window.TrySetResult(window);
        while (GetMessageW(out var message, IntPtr.Zero, 0, 0) > 0) _ = DispatchMessageW(ref message);
        _ = DestroyWindow(window);
    }

    internal Task<IntPtr> Ready => _window.Task;

    private IntPtr Receive(IntPtr window, uint message, UIntPtr parameter, IntPtr payload)
    {
        switch (message)
        {
            case 0x0010: // WM_CLOSE
                PostQuitMessage(0);
                return IntPtr.Zero;
            case 0x001a: // WM_SETTINGCHANGE
            case 0x001e: // WM_TIMECHANGE
                TimeZoneInfo.ClearCachedData();
                Interlocked.Increment(ref _clockVersion);
                Changed.Pulse();
                return IntPtr.Zero;
            case 0x0218: // WM_POWERBROADCAST
                switch (parameter.ToUInt32())
                {
                    case 4: // PBT_APMSUSPEND
                        Volatile.Write(ref _suspended, 1);
                        Changed.Pulse();
                        break;
                    case 7 or 18: // PBT_APMRESUMESUSPEND / PBT_APMRESUMEAUTOMATIC
                        if (Interlocked.Exchange(ref _suspended, 0) != 0 || parameter.ToUInt32() == 18)
                            Interlocked.Increment(ref _resumeVersion);
                        TimeZoneInfo.ClearCachedData();
                        Interlocked.Increment(ref _clockVersion);
                        Changed.Pulse();
                        break;
                }
                return new IntPtr(1);
        }
        return DefWindowProcW(window, message, parameter, payload);
    }

    public void Dispose()
    {
        if (_window.Task.IsCompletedSuccessfully) _ = PostMessageW(_window.Task.Result, 0x0010, UIntPtr.Zero, IntPtr.Zero);
        _thread.Join(TimeSpan.FromSeconds(5));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        private IntPtr _window;
        private uint _message;
        private UIntPtr _parameter;
        private IntPtr _payload;
        private uint _time;
        private int _x, _y;
        private uint _private;
    }

    private delegate IntPtr WindowProcedure(IntPtr window, uint message, UIntPtr parameter, IntPtr payload);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint extended, string kind, string name, uint style, int x, int y,
        int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtrW(IntPtr window, int index, IntPtr value);
    [DllImport("user32.dll")]
    private static extern int GetMessageW(out Message message, IntPtr window, uint minimum, uint maximum);
    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref Message message);
    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr window, uint message, UIntPtr parameter, IntPtr payload);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr window);
    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr window, uint message, UIntPtr parameter, IntPtr payload);
    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int code);
}
