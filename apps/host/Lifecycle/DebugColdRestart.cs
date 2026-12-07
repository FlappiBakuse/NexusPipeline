using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Settings;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Host.Desktop;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Host.Lifecycle;

[SupportedOSPlatform("windows")]
internal sealed class DebugColdRestart(DebugRuntimeCoordinator coordinator, DebugSessionState session,
    InstanceLease lease, RuntimeConfigStore configuration, NexusStateDatabase database, HostLifecycle lifecycle,
    ResourceLeaseManager resources, IHostApplicationLifetime application, OwnedDesktop? ownedDesktop, DesktopControl? desktopControl,
    bool launchDesktop, int port, HostSettingsService settings)
{
    private readonly object _gate = new();

    internal DebugRuntimeCoordinator.Intent Accept(HttpResponse response, DebugProfile target, int historyScale, DebugSeedMode mode,
        bool regenerate, (bool Visible, string Route)? window)
    {
        lock (_gate)
        {
            if (target == session.ActiveProfile && (!session.IsSimulation ||
                !regenerate && mode == session.SeedMode && (target != DebugProfile.Heavy || historyScale == session.HistoryScale)))
                throw new ControlRequestException(409, "debug_profile_unchanged");
            var operation = Guid.NewGuid();
            var drain = lease.PublishExecution(() => lifecycle.BeginCompletionDrain(operation, onlyWhenIdle: true, drainReferences: true))
                ?? throw new ControlRequestException(409, "debug_switch_busy");
            ResourceOperationLease? claim = null;
            DebugRuntimeCoordinator.Intent? intent = null;
            try
            {
                if (!drain.TryReserve() || !drain.TryEnterEffect()) throw new ControlRequestException(409, "debug_switch_busy");
                var reserved = resources.TryCompletePayload(drain).Lease ?? throw new ControlRequestException(409, "debug_switch_busy");
                claim = reserved;
                VerifyQuiescent();
                var windowIntent = launchDesktop && window is { } current
                    ? new UpdateWindowIntent(settings.Read().Effective.Desktop.Mode == DesktopMode.Desktop
                        ? UpdateWindowMode.Desktop : UpdateWindowMode.Browser, current.Visible, current.Route)
                    : null;
                var accepted = coordinator.Request(session, target, historyScale, mode, operation);
                intent = accepted;
                response.OnCompleted(() => ContinueAsync(accepted, drain, reserved, windowIntent));
                return accepted;
            }
            catch
            {
                if (intent is not null) coordinator.Cancel(intent);
                Release(drain, claim);
                throw;
            }
        }
    }

    private void VerifyQuiescent()
    {
        var config = configuration.Read(true);
        if (!config.DebugEnabled) throw new ControlRequestException(404, "debug_disabled");
        if (database.Recovery.RequiresConfirmation || database.HistoryRebuildPending || !session.IsSimulation && config.Diagnostics.Count != 0)
            throw new ControlRequestException(409, "debug_switch_busy");
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        if ((long)DatabaseConnections.Scalar(connection, """
            SELECT EXISTS(SELECT 1 FROM operations WHERE status='accepted') OR
                EXISTS(SELECT 1 FROM pending_retries r WHERE r.outcome_operation_id IS NULL
                    AND NOT EXISTS(SELECT 1 FROM operations WHERE operation_id=r.next_operation_id));
            """) != 0)
            throw new ControlRequestException(409, "debug_switch_busy");
    }

    private async Task ContinueAsync(DebugRuntimeCoordinator.Intent intent, HostCompletionDrain drain, ResourceOperationLease claim,
        UpdateWindowIntent? window)
    {
        try
        {
            using var successor = StartSuccessor(lease.Instance.RuntimeRoot, launchDesktop, port, window);
            if (ownedDesktop is not null)
            {
                using var exit = resources.PrepareDesktopExit(drain, claim);
                try { await ownedDesktop.ExitForMaintenanceAsync(desktopControl!, exit, application.ApplicationStopping); }
                catch (OperationCanceledException) { Console.Error.WriteLine("debug_desktop_exit_timed_out"); }
            }
            application.StopApplication();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            coordinator.Cancel(intent);
            Console.Error.WriteLine($"debug_successor_start_failed {error.HResult}");
        }
        finally
        {
            if (application.ApplicationStopping.IsCancellationRequested) claim.Dispose();
            else Release(drain, claim);
        }
    }

    private static void Release(HostCompletionDrain drain, ResourceOperationLease? claim)
    {
        claim?.Dispose();
        if (!drain.ReleaseFinishedEffect()) _ = drain.TryCancel();
    }

    private static Process StartSuccessor(string runtimeRoot, bool desktop, int port, UpdateWindowIntent? window)
    {
        using var current = Process.GetCurrentProcess();
        var executable = PhysicalPathPolicy.RuntimeProcessPath();
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        if (Path.GetFileName(executable).Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Path.GetFullPath(Environment.GetCommandLineArgs()[0]));
        foreach (var argument in new[] { "debug-resume", current.Id.ToString(CultureInfo.InvariantCulture),
            current.StartTime.ToFileTimeUtc().ToString(CultureInfo.InvariantCulture), desktop ? "desktop" : "serve",
            "--runtime-root", runtimeRoot, "--port", port.ToString(CultureInfo.InvariantCulture) })
            start.ArgumentList.Add(argument);
        if (window is not null)
            foreach (var argument in WindowArguments(window)) start.ArgumentList.Add(argument);
        return Process.Start(start) ?? throw new IOException("debug_successor_start_failed");
    }

    internal static string? NormalizeWindowRoute(string? route)
    {
        if (route?.StartsWith("/#/", StringComparison.Ordinal) == true) route = route[2..];
        return route is { Length: > 0 and <= 256 } && route[0] == '/' && !route.StartsWith("//", StringComparison.Ordinal) &&
            route.IndexOfAny(['\\', '?', '#', '%', ':']) < 0 && !route.Any(char.IsControl) ? route : null;
    }

    internal static string[] WindowArguments(UpdateWindowIntent window) => ["--window-mode",
        window.Mode == UpdateWindowMode.Desktop ? "desktop" : "browser", "--window-visible", window.Visible ? "true" : "false",
        "--window-route", window.Route];

    internal static bool TryReadWindowArguments(string[] arguments, out UpdateWindowIntent? window)
    {
        window = null;
        if (arguments.Length == 0) return true;
        if (arguments is not ["--window-mode", "desktop" or "browser", "--window-visible", "true" or "false", "--window-route", var route] ||
            NormalizeWindowRoute(route) is not { } path) return false;
        window = new(arguments[1] == "desktop" ? UpdateWindowMode.Desktop : UpdateWindowMode.Browser, arguments[3] == "true", path);
        return true;
    }

    internal static async Task WaitForPredecessorAsync(int pid, long createdAt)
    {
        if (pid == Environment.ProcessId) throw new IOException("debug_predecessor_invalid");
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return; }
        using (process)
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60)))
        {
            try
            {
                if (process.HasExited || process.StartTime.ToFileTimeUtc() != createdAt) return;
                await process.WaitForExitAsync(deadline.Token);
            }
            catch (InvalidOperationException) when (process.HasExited) { }
            catch (OperationCanceledException) { throw new IOException("debug_predecessor_exit_timeout"); }
        }
    }
}
