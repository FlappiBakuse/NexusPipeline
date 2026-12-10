using System.Diagnostics;
using System.Runtime.Versioning;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Settings;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Host.Lifecycle;

[SupportedOSPlatform("windows")]
internal sealed class DebugColdRestart(DebugRuntimeCoordinator coordinator, DebugSessionState session,
    InstanceLease lease, RuntimeConfigStore configuration, NexusStateDatabase database, HostLifecycle lifecycle,
    ResourceLeaseManager resources, IHostApplicationLifetime application, HostServiceRestart restart, int port,
    DebugRunningProjection running, DebugExecutionSimulator? execution)
{
    private int _switching;

    internal async Task<DebugRuntimeCoordinator.Intent> AcceptAsync(HttpResponse response, DebugProfile target, int historyScale, DebugSeedMode mode,
        bool regenerate)
    {
        if (Interlocked.Exchange(ref _switching, 1) != 0) throw new ControlRequestException(409, "debug_switch_busy");
        HostCompletionDrain? drain = null;
        ResourceOperationLease? claim = null;
        DebugRuntimeCoordinator.Intent? intent = null;
        try
        {
            if (target == session.ActiveProfile && (!session.IsSimulation ||
                !regenerate && mode == session.SeedMode && (target != DebugProfile.Heavy || historyScale == session.HistoryScale)))
                throw new ControlRequestException(409, "debug_profile_unchanged");
            var operation = Guid.NewGuid();
            drain = lease.PublishExecution(() => lifecycle.BeginCompletionDrain(operation, onlyWhenIdle: true, drainReferences: true))
                ?? throw new ControlRequestException(409, "debug_switch_busy");
            await ReserveAsync(drain);
            if (!drain.TryEnterEffect()) throw new ControlRequestException(409, "debug_switch_busy");
            var reserved = resources.TryCompletePayload(drain).Lease ?? throw new ControlRequestException(409, "debug_switch_busy");
            claim = reserved;
            if (execution is not null) await execution.DrainAsync();
            running.Retire();
            VerifyQuiescent();
            var accepted = coordinator.Request(session, target, historyScale, mode, operation);
            intent = accepted;
            response.OnCompleted(async () =>
            {
                using (reserved) await restart.StopAsync(application, "debug");
            });
            restart.NextDebug = new(operation, port);
            return accepted;
        }
        catch
        {
            if (intent is not null) coordinator.Cancel(intent);
            if (drain is not null) Release(drain, claim);
            execution?.Resume();
            running.Resume();
            Volatile.Write(ref _switching, 0);
            throw;
        }
    }

    private async Task ReserveAsync(HostCompletionDrain drain)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var released = lifecycle.ObserveWorkRelease();
            while (!drain.TryReserve())
            {
                await released.WaitAsync(deadline.Token);
                released = lifecycle.ObserveWorkRelease();
            }
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            throw new ControlRequestException(409, "debug_switch_busy");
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

    private static void Release(HostCompletionDrain drain, ResourceOperationLease? claim)
    {
        claim?.Dispose();
        if (!drain.ReleaseFinishedEffect()) _ = drain.TryCancel();
    }

    internal static string? NormalizeWindowRoute(string? route)
    {
        if (route?.StartsWith("/#/", StringComparison.Ordinal) == true) route = route[2..];
        return route is { Length: > 0 and <= 256 } && route[0] == '/' && !route.StartsWith("//", StringComparison.Ordinal) &&
            route.IndexOfAny(['\\', '?', '#', '%', ':']) < 0 && !route.Any(char.IsControl) ? route : null;
    }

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
