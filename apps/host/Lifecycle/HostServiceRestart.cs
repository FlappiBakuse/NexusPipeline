using System.Diagnostics;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Host.Composition;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Control;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Networking;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Host.Desktop;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Extensions;

namespace NexusPipeline.Host.Lifecycle;

internal sealed record HostRestartReply(Guid OperationId, Guid InstanceId, int ProcessId, int Port, string State);

internal sealed record HostRestartTarget(HostRestartReply Reply, string Origin, bool IsLocal, ControlListener.RestartReservation Listener)
{
    internal string Path => "/control/v1/maintenance/restart/" + Reply.OperationId.ToString("D");
    internal string Address => new UriBuilder(Origin) { Port = Reply.Port }.Uri.GetLeftPart(UriPartial.Authority);

    internal bool AllowsObserver(HttpContext context, bool isLocal) =>
        isLocal == IsLocal && context.Request.Path.Value == Path && !context.Request.QueryString.HasValue &&
        context.Request.Headers.Origin.Count == 1 && context.Request.Headers.Origin[0] == Origin &&
        context.Request.Scheme + "://" + context.Request.Host.Value == Address &&
        (HttpMethods.IsGet(context.Request.Method) || IsPreflight(context.Request));

    private bool IsPreflight(HttpRequest request) =>
        !IsLocal && Address != Origin && HttpMethods.IsOptions(request.Method) &&
        request.Headers.AccessControlRequestMethod.Count == 1 && request.Headers.AccessControlRequestMethod[0] == "GET" &&
        request.Headers.AccessControlRequestHeaders.Count == 1 &&
        string.Equals(request.Headers.AccessControlRequestHeaders[0], "Authorization", StringComparison.OrdinalIgnoreCase);
}

internal sealed record DebugRestartTarget(Guid OperationId, int Port);

internal sealed class HostServiceRestart(HostRestartTarget? previous, DebugRestartTarget? previousDebug, StartupProgress? progress)
{
    private int _ready;
    internal HostRestartTarget? Previous { get; } = previous;
    internal HostRestartTarget? Next { get; set; }
    internal DebugRestartTarget? PreviousDebug { get; } = previousDebug;
    internal DebugRestartTarget? NextDebug { get; set; }
    internal bool IsRestart => Previous is not null || PreviousDebug is not null;
    internal bool IsReady => Volatile.Read(ref _ready) == 1;
    internal void Ready() => Volatile.Write(ref _ready, 1);

    internal HostRestartReply? Read(Guid operationId) =>
        IsReady && Previous is { } target && target.Reply.OperationId == operationId
            ? target.Reply with { State = "ready" } : null;

    [SupportedOSPlatform("windows")]
    internal async Task StopAsync(IHostApplicationLifetime application, string reason)
    {
        try
        {
            if (progress is not null) await progress.RestartingAsync(reason);
        }
        finally { application.StopApplication(); }
    }
}

internal sealed record HostHandoffDiagnostic(Guid InstanceId, Guid OperationId, string Stage, HostCompletionActivity? Activity)
{
    private static readonly object Key = new();

    internal static void Attach(Exception error, HostHandoffDiagnostic diagnostic)
    {
        if (!error.Data.IsReadOnly) error.Data[Key] = diagnostic;
    }

    internal static HostHandoffDiagnostic? Read(Exception error) => error.Data[Key] as HostHandoffDiagnostic;
}

[SupportedOSPlatform("windows")]
internal sealed class HostMaintenanceController : IAsyncDisposable
{
    internal static bool ProductUpdatesAvailable => HostUpdateService.ProductUpdatesAvailable;
    internal static void RequireProductUpdates()
    {
        if (!ProductUpdatesAvailable) throw new ControlRequestException(503, HostUpdateService.ProductUpdatesUnavailable);
    }

    private readonly SemaphoreSlim _serial = new(1, 1);
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly InstanceLease _lease;
    private readonly ContractReader _contracts;
    private readonly PayloadApplyRoots _roots;
    private readonly HostLifecycle _lifecycle;
    private readonly ResourceLeaseManager _resources;
    private readonly IHostApplicationLifetime _application;
    private readonly NativeClientBinding? _desktop;
    private readonly DesktopControl? _desktopControl;
    private readonly NexusPipeline.Host.Desktop.OwnedDesktop? _ownedDesktop;
    private readonly NexusPipeline.Platform.Scheduling.PersistentScheduleService? _scheduling;
    private readonly HostServiceRestart? _serviceRestart;
    private readonly ExtensionPackageService? _packages;
    private readonly int _webPort;
    private readonly int? _mcpPort;
    private readonly bool _remote;
    private ResourceOperationLease? _handoffRoot;
    private StagedHostUpdate? _handoff;
    private Process? _helper;
    private HostCompletionDrain? _drain;
    private Task? _flight;
    private Guid _operationId;
    private bool _handedOff, _stopping;
    private ResourceOperationLease? _restartRoot;
    private NativeClientBinding? _updateWindow;
    internal string? FailureCode { get; private set; }
    internal bool HasDesktop => _ownedDesktop is not null;

    internal HostMaintenanceController(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ContractReader contracts, PayloadApplyRoots roots, HostLifecycle lifecycle, ResourceLeaseManager resources,
        IHostApplicationLifetime application, NativeClientBinding? desktop,
        NexusPipeline.Host.Desktop.OwnedDesktop? ownedDesktop,
        NexusPipeline.Platform.Scheduling.PersistentScheduleService? scheduling,
        DesktopControl? desktopControl, HostServiceRestart? serviceRestart, ExtensionPackageService? packages, int webPort, int? mcpPort,
        bool remote)
    {
        _instance = instance; _database = database; _lease = lease; _contracts = contracts; _roots = roots;
        _lifecycle = lifecycle; _resources = resources; _application = application; _desktop = desktop;
        _ownedDesktop = ownedDesktop; _scheduling = scheduling;
        _desktopControl = desktopControl;
        _serviceRestart = serviceRestart; _packages = packages; _webPort = webPort; _mcpPort = mcpPort;
        _remote = remote;
    }

    internal async Task<HostRestartReply> RestartAsync(Guid operationId, string origin, AuthenticatedControlRequest request,
        HttpResponse response, CancellationToken cancellation)
    {
        var entered = false;
        var stage = "admission";
        try
        {
            await _serial.WaitAsync(cancellation);
            entered = true;
            if (_stopping || _serviceRestart is null || _packages is null || operationId == Guid.Empty ||
                _flight is { IsCompleted: false } || _handoff is not null || _desktop is not null && _ownedDesktop is null)
                throw Invalid();
            stage = "drain";
            var drain = await _packages.AdmitRestartAsync(() =>
            {
                request.Require(ControlCapability.MaintenanceRestart, cancellation);
                return _lease.PublishExecution(() =>
                {
                    cancellation.ThrowIfCancellationRequested();
                    return _lifecycle.BeginCompletionDrain(operationId, onlyWhenIdle: true, drainReferences: true);
                }, cancellation);
            }, cancellation) ?? throw Invalid();
            _drain = drain;
            try
            {
                cancellation.ThrowIfCancellationRequested();
                stage = "reservation";
                var workReleased = _lifecycle.ObserveWorkRelease();
                while (!drain.TryReserve())
                {
                    await workReleased.WaitAsync(cancellation);
                    workReleased = _lifecycle.ObserveWorkRelease();
                }
                cancellation.ThrowIfCancellationRequested();
                if (!drain.TryEnterEffect()) throw Invalid();
                stage = "payload";
                _restartRoot = _resources.TryCompletePayload(drain).Lease ?? throw Invalid();
                stage = "listener";
                var saved = new HostSettingsStore(_database).Read().Values.Service;
                var target = ControlListener.PrepareRestart(saved, _webPort, _mcpPort, _remote);
                try
                {
                    request.Require(ControlCapability.MaintenanceRestart, cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    var reply = new HostRestartReply(operationId, _instance.InstanceId, Environment.ProcessId, target.Port, "restarting");
                    response.OnCompleted(() => _serviceRestart.StopAsync(_application, "service"));
                    _serviceRestart.Next = new(reply, origin, request.Origin == ControlOrigin.Local, target);
                    _stopping = true;
                    return reply;
                }
                catch { target.Dispose(); throw; }
            }
            catch (Exception primary)
            {
                try
                {
                    _restartRoot?.Dispose(); _restartRoot = null;
                    if (!drain.ReleaseFinishedEffect() && !drain.TryCancel()) throw Invalid();
                    _drain = null;
                }
                catch (Exception secondary)
                {
                    throw new IOException("host_restart_cleanup_failed", new AggregateException(primary, secondary));
                }
                throw;
            }
        }
        catch (Exception error)
        {
            HostHandoffDiagnostic.Attach(error, new(_instance.InstanceId, operationId, stage,
                stage == "drain" ? _lifecycle.ReadCompletionActivity() : null));
            throw;
        }
        finally { if (entered) _serial.Release(); }
    }

    internal IReadOnlyList<PendingHostUpdate> Pending() => ProductUpdatesAvailable ? Operations.Pending() : [];

    internal HostUpdateOperation? Read(Guid operationId, string subject)
    {
        RequireProductUpdates();
        return (Operations.Read(operationId, subject) ?? (subject.StartsWith("local:", StringComparison.Ordinal)
            ? Operations.Read(operationId, HostAutomaticUpdates.Subject) : null))?.Snapshot(operationId);
    }

    internal HostUpdateOperation? Cancel(Guid operationId, string subject)
    {
        RequireProductUpdates();
        _lease.RequireReal();
        var updates = Operations;
        var current = updates.Read(operationId, subject);
        if (current is null && subject.StartsWith("local:", StringComparison.Ordinal))
            current = updates.Read(operationId, HostAutomaticUpdates.Subject);
        if (current is null || current.State == HostUpdateState.Cancelled) return current?.Snapshot(operationId);
        if (current.State != HostUpdateState.Pending) throw Invalid();
        var cancelled = current with { State = HostUpdateState.Cancelled };
        updates.Change(operationId, current, cancelled);
        HostPayloadExchange.Discard(_roots.HostPayloadRoot, cancelled);
        return cancelled.Snapshot(operationId);
    }

    internal async Task BindWindowAsync(NativeClientBinding window, CancellationToken cancellation)
    {
        RequireProductUpdates();
        await _serial.WaitAsync(cancellation);
        try
        {
            if (_stopping || _flight is { IsCompleted: false } || _handoff is not null ||
                Interlocked.CompareExchange(ref _updateWindow, window, null) is not null) throw Invalid();
        }
        finally { _serial.Release(); }
    }

    internal void ReleaseWindow(NativeClientBinding window) => Interlocked.CompareExchange(ref _updateWindow, null, window);

    internal async Task<HostUpdateOperation> StartAsync(Guid operationId, string subject, CancellationToken cancellation,
        NativeClientBinding? window)
    {
        RequireProductUpdates();
        _lease.RequireReal();
        await _serial.WaitAsync(cancellation);
        var stage = "update-admission";
        try
        {
            if (_stopping) throw Invalid();
            if (subject.StartsWith("local:", StringComparison.Ordinal) && Operations.Read(operationId, subject) is null &&
                Operations.Read(operationId, HostAutomaticUpdates.Subject) is not null) subject = HostAutomaticUpdates.Subject;
            var current = Read(operationId, subject) ?? throw new IOException("maintenance_operation_missing");
            if (current.State is HostUpdateState.Completed or HostUpdateState.Cancelled) return current;
            if (Volatile.Read(ref _updateWindow) is { } bound && !ReferenceEquals(bound, window)) throw Invalid();
            if (_handoff is not null && _operationId == operationId) return current;
            if (_flight is { IsCompleted: false } || current.State != HostUpdateState.Pending) throw Invalid();
            if (_desktop is not null && _ownedDesktop is null) throw new IOException("maintenance_desktop_family_proof_required");
            stage = "update-drain";
            _drain = _lease.PublishExecution(() =>
            {
                var idle = current.Timing == HostUpdateTiming.WhenIdle;
                if (idle && _scheduling?.BlocksAutomaticUpdate(TimeSpan.FromMinutes(5)) == true) return null;
                return _lifecycle.BeginCompletionDrain(operationId, onlyWhenIdle: idle, drainReferences: false);
            }) ?? throw Invalid();
            _operationId = operationId;
            try
            {
                if (!_drain.TryReserve() || !_drain.TryEnterEffect()) throw Invalid();
                stage = "update-prepare-handoff";
                _handoffRoot = _resources.TryCompletePayload(_drain).Lease ?? throw Invalid();
                cancellation.ThrowIfCancellationRequested();
                var pending = Operations.Read(operationId, subject) ?? throw Invalid();
                if (pending.State != HostUpdateState.Pending) throw Invalid();
                var trust = UpdateReleaseTrust.Configured() ?? throw Invalid();
                var release = UpdateFeedStore.RequireCurrent(_instance, _database, _contracts, new(trust.Policy),
                    pending.Feed, pending.Version);
                if (release.PayloadManifestSha256 != pending.Manifest) throw Invalid();
                var starting = pending with { HandoffId = Guid.NewGuid(), State = HostUpdateState.Starting };
                Operations.Change(operationId, pending, starting);
                _handoff = starting;
                var windowExit = window is null ? Task.CompletedTask : WaitForWindowAsync(window);
                _flight = Task.Run(() => CloseDesktopAsync(windowExit));
                return starting.Snapshot(operationId);
            }
            catch (Exception primary)
            {
                try { await AbortUnhandedAsync(); }
                catch (Exception secondary)
                {
                    FailureCode = "maintenance_handoff_blocked";
                    var cleanup = new CleanupFailures();
                    cleanup.Add(secondary); cleanup.Preserve(primary);
                }
                throw;
            }
        }
        catch (Exception error)
        {
            HostHandoffDiagnostic.Attach(error, new(_instance.InstanceId, operationId, stage,
                stage == "update-drain" ? _lifecycle.ReadCompletionActivity() : null));
            throw;
        }
        finally { _serial.Release(); }
    }

    private async Task WaitForWindowAsync(NativeClientBinding window)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_application.ApplicationStopping);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        await window.WaitForExitAsync(deadline.Token);
    }

    private async Task CloseDesktopAsync(Task windowExit)
    {
        var stage = "desktop-exit";
        int? exit = null;
        try
        {
            await windowExit;
            var handoff = _handoff ?? throw Invalid();
            if (_ownedDesktop is not null)
            {
                stage = "desktop-family-exit";
                using var prepared = _resources.PrepareDesktopExit(_drain!, _handoffRoot!);
                await _ownedDesktop.ExitForMaintenanceAsync(_desktopControl!, prepared, _application.ApplicationStopping);
            }
            stage = "helper-ready";
            _helper = await MaintenanceApplication.LaunchWorkerAsync(_instance, _roots.HostPayloadRoot, _operationId,
                handoff, recovering: false, _application.ApplicationStopping);
            _handedOff = true;
            _application.StopApplication();
        }
        catch (Exception error) when (IsHandoffFailure(error))
        {
            if (_helper is { HasExited: true }) exit = _helper.ExitCode;
            await RecordUnhandedFailureAsync("maintenance_desktop_or_helper_not_ready", stage, error, exit);
        }
    }

    private async Task RecordUnhandedFailureAsync(string code, string stage, Exception error, int? exitCode)
    {
        FailureCode = code;
        Exception? cleanup = null;
        try { await AbortUnhandedAsync(); }
        catch (Exception blocked) when (IsHandoffFailure(blocked))
        {
            FailureCode = "maintenance_handoff_blocked";
            cleanup = blocked;
        }
        MaintenanceDiagnostic.Record(_instance, _operationId, "controller", stage, error, cleanup, exitCode);
    }

    private async Task AbortUnhandedAsync()
    {
        if (_handedOff) throw Invalid();
        if (_helper is not null) await MaintenanceEntry.StopAsync(_helper);
        if (_handoff is { } update)
        {
            HostPayloadExchange.RollBack(_instance, _roots.HostPayloadRoot, Operations, _operationId, update);
            var worker = HostPayloadExchange.WorkerDirectory(_roots.HostPayloadRoot, update);
            if (Directory.Exists(worker)) OwnedDirectoryTree.DeleteDirectory(worker);
        }
        ReleaseInputs();
        if (_drain is { } drain)
        {
            if (!drain.ReleaseFinishedEffect() && !drain.TryCancel()) throw Invalid();
            _drain = null;
        }
    }

    private UpdateOperations Operations => new(_database);

    private void ReleaseInputs()
    {
        _helper?.Dispose(); _helper = null;
        _handoffRoot?.Dispose(); _handoffRoot = null;
        _handoff = null;
    }

    public async ValueTask DisposeAsync()
    {
        _stopping = true;
        if (_flight is { } flight) await flight.WaitAsync(TimeSpan.FromSeconds(40));
        if (!_handedOff && _handoff is not null) await AbortUnhandedAsync();
        _restartRoot?.Dispose();
        ReleaseInputs(); _drain?.Dispose(); _serial.Dispose();
    }
    private static bool IsHandoffFailure(Exception error) => error is IOException or OperationCanceledException or
        System.ComponentModel.Win32Exception or InvalidOperationException or SqliteException or System.Text.Json.JsonException or
        UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or ArgumentException;
    private static IOException Invalid() => new("maintenance_handoff_unavailable");
}
