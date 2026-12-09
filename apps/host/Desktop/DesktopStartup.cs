using NexusPipeline.Platform.Composition;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Host.Composition;
using NexusPipeline.Host.Lifecycle;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Settings;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace NexusPipeline.Host.Desktop;

[SupportedOSPlatform("windows")]
internal static class DesktopConsole
{
    internal static void AttachParent()
    {
        var kinds = new[] { -10, -11, -12 };
        var handles = kinds.Select(GetStdHandle).ToArray();
        var redirected = handles.Select(handle => GetFileType(handle) is 1 or 3).ToArray();
        if (!AttachConsole(uint.MaxValue)) return;
        // Attaching can replace inherited streams; callers own their pipe/file redirections.
        for (var index = 0; index < kinds.Length; index++)
            if (redirected[index]) SetStdHandle(kinds[index], handles[index]);
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AttachConsole(uint processId);
    [DllImport("kernel32.dll")] private static extern IntPtr GetStdHandle(int kind);
    [DllImport("kernel32.dll")] private static extern uint GetFileType(IntPtr handle);
    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetStdHandle(int kind, IntPtr handle);
}

internal static class DesktopStartup
{
    [SupportedOSPlatform("windows")]
    public static async Task<int> RunAsync(string runtimeRoot, int? requestedPort, int? nativeClientProcessId,
        InstanceLease? startupLease, bool maintenanceRestart,
        bool launchDesktop, UpdateWindowIntent? resumeWindow, (string Directory, ExtensionStoreChannel Channel)? installationBundle,
        bool showStartupProgress)
    {
        var instance = startupLease?.Instance ?? new InstanceRoot(new()).OpenOrCreate(runtimeRoot);
        var desktopRequested = launchDesktop || resumeWindow is { Mode: not UpdateWindowMode.Headless };
        StartupProgress? progress = null;
        var activatePending = false;
        using var activation = desktopRequested ? await DesktopActivation.OpenAsync(instance.InstanceId, () =>
        {
            if (progress is { } current) current.Activate();
            else activatePending = true;
        }) : null;
        if (desktopRequested && activation is null) return 0;
        using var lease = startupLease ?? InstanceLease.Acquire(instance, new());
        using var diagnostics = HostDiagnosticWriter.Install(instance);
        try
        {
            var debugStorage = new DebugRuntimeCoordinator(instance);
            var debugSession = debugStorage.PrepareBeforeStartup(lease, installationBundle is not null);
            lease.BindDebugSession(debugSession);
            if (desktopRequested)
            {
                progress = new(instance, PhysicalPathPolicy.RuntimeApplicationDirectory(),
                    lease, resumeWindow, showStartupProgress, debugSession.IsSimulation ? debugStorage.DesktopProfile : null);
                if (activatePending) progress.Activate();
            }
            HostRestartTarget? previous = null;
            DebugRestartTarget? previousDebug = null;
            while (true)
            {
                var restart = new HostServiceRestart(previous, previousDebug, progress);
                try
                {
                    var result = await ApplicationHost.RunCoreAsync(previous?.Reply.Port ?? previousDebug?.Port ?? requestedPort,
                        nativeClientProcessId, lease, maintenanceRestart, resumeWindow, installationBundle,
                        showStartupProgress && !restart.IsRestart, progress, restart, debugStorage, debugSession);
                    previous = restart.Next;
                    previousDebug = restart.NextDebug;
                    if (previous is null && previousDebug is null) return result;
                    lease.BeginServiceGeneration(switchDebugSession: previousDebug is not null);
                    if (previousDebug is not null)
                    {
                        debugSession = debugStorage.PrepareBeforeStartup(lease, false);
                        lease.BindDebugSession(debugSession);
                    }
                }
                catch { restart.Next?.Listener.Dispose(); throw; }
                finally { restart.Previous?.Listener.Dispose(); }
            }
        }
        catch (Exception error) when (desktopRequested)
        {
            Console.Error.WriteLine($"startup_failed {StartupProgress.Reason(error)}");
            if (progress is not null) await progress.FailAsync(error);
            else StartupProgress.ShowFailure(StartupProgress.Reason(error), error.HResult, instance.RuntimeRoot);
            return 1;
        }
        finally { progress?.Dispose(); }
    }

}

internal sealed class HostDiagnosticWriter(RuntimeDiagnosticLog log, TextWriter original) : TextWriter
{
    public override Encoding Encoding => original.Encoding;

    internal static HostDiagnosticWriter Install(RuntimeInstance instance)
    {
        var writer = new HostDiagnosticWriter(new(instance, maintenance: false), Console.Error);
        Console.SetError(writer);
        return writer;
    }

    public override void Write(char value) => Write(value.ToString());
    public override void Write(string? value) => Write(value.AsSpan());

    public override void Write(ReadOnlySpan<char> buffer)
    {
        log.Append(buffer, newLine: false);
        original.Write(buffer);
    }

    public override void WriteLine(string? value)
    {
        log.Append(value.AsSpan(), newLine: true);
        original.WriteLine(value);
    }

    public override void Flush() => original.Flush();

    protected override void Dispose(bool disposing)
    {
        if (disposing) Console.SetError(original);
        base.Dispose(disposing);
    }
}
