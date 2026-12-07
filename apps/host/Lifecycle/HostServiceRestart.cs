using NexusPipeline.Platform.Composition;
using NexusPipeline.Host.Composition;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Control;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Networking;
using NexusPipeline.Host.Control.Http;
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

internal sealed class HostServiceRestart(HostRestartTarget? previous)
{
    private int _ready;
    internal HostRestartTarget? Previous { get; } = previous;
    internal HostRestartTarget? Next { get; set; }
    internal void Ready() => Volatile.Write(ref _ready, 1);

    internal HostRestartReply? Read(Guid operationId) =>
        Volatile.Read(ref _ready) == 1 && Previous is { } target && target.Reply.OperationId == operationId
            ? target.Reply with { State = "ready" } : null;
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
    private readonly MaintenanceStartupOrigin? _inheritedOrigin;
    private readonly NexusPipeline.Platform.Scheduling.PersistentScheduleService? _scheduling;
    private readonly HostServiceRestart? _serviceRestart;
    private readonly ExtensionPackageService? _packages;
    private readonly int _webPort;
    private readonly int? _mcpPort;
    private readonly bool _remote;
    private readonly UpdateReleaseTrust? _trust = UpdateReleaseTrust.Configured();
    private PreparedUpdateHandoff? _handoff;
    private MaintenanceBootstrapPayload? _bootstrap;
    private HelperReadyServer? _ready;
    private MaintenanceStartupJob? _helper;
    private MaintenanceStartupOrigin? _ownedOrigin;
    private HostCompletionDrain? _drain;
    private Task? _flight;
    private Guid _operationId;
    private string? _subject;
    private bool _handedOff, _stopping;
    private ResourceOperationLease? _restartRoot;
    private NativeClientBinding? _updateWindow;
    internal string? FailureCode { get; private set; }
    internal bool HasDesktop => _ownedDesktop is not null;

    internal HostMaintenanceController(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ContractReader contracts, PayloadApplyRoots roots, HostLifecycle lifecycle, ResourceLeaseManager resources,
        IHostApplicationLifetime application, NativeClientBinding? desktop, MaintenanceStartupOrigin? inheritedOrigin,
        NexusPipeline.Host.Desktop.OwnedDesktop? ownedDesktop,
        NexusPipeline.Platform.Scheduling.PersistentScheduleService? scheduling,
        DesktopControl? desktopControl, HostServiceRestart? serviceRestart, ExtensionPackageService? packages, int webPort, int? mcpPort,
        bool remote)
    {
        _instance = instance; _database = database; _lease = lease; _contracts = contracts; _roots = roots;
        _lifecycle = lifecycle; _resources = resources; _application = application; _desktop = desktop;
        _inheritedOrigin = inheritedOrigin; _ownedDesktop = ownedDesktop; _scheduling = scheduling;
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
                    response.OnCompleted(() =>
                    {
                        _application.StopApplication();
                        return Task.CompletedTask;
                    });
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

    internal IReadOnlyList<PendingHostUpdate> Pending() => ProductUpdatesAvailable ? Store().Pending() : [];

    internal HostUpdateOperation? Read(Guid operationId, string subject)
    {
        RequireProductUpdates();
        return Store().Read(operationId, subject) ?? (subject.StartsWith("local:", StringComparison.Ordinal)
            ? Store().Read(operationId, HostAutomaticUpdates.Subject) : null);
    }

    internal HostUpdateOperation? Cancel(Guid operationId, string subject)
    {
        RequireProductUpdates();
        _lease.RequireReal();
        var store = Store();
        return store.Read(operationId, subject) is not null ? store.Cancel(operationId, subject) :
            subject.StartsWith("local:", StringComparison.Ordinal) ? store.Cancel(operationId, HostAutomaticUpdates.Subject) : null;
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
            if (subject.StartsWith("local:", StringComparison.Ordinal) && Store().Read(operationId, subject) is null &&
                Store().Read(operationId, HostAutomaticUpdates.Subject) is not null) subject = HostAutomaticUpdates.Subject;
            var current = Read(operationId, subject) ?? throw new IOException("maintenance_operation_missing");
            if (current.State is HostUpdateState.Completed or HostUpdateState.Cancelled) return current;
            if (Volatile.Read(ref _updateWindow) is { } bound && !ReferenceEquals(bound, window)) throw Invalid();
            if (_handoff?.Plan.OperationId == operationId) return current;
            if (_flight is { IsCompleted: false } || current.State != HostUpdateState.Pending) throw Invalid();
            if (_desktop is not null && _ownedDesktop is null) throw new IOException("maintenance_desktop_family_proof_required");
            if (_trust is null) throw new IOException("maintenance_release_trust_unavailable");
            var store = Store();
            stage = "update-origin";
            var origin = _inheritedOrigin ?? (_ownedOrigin ??= MaintenanceStartupOrigin.CaptureUnjobbedProcess());
            stage = "update-drain";
            _drain = _lease.PublishExecution(() =>
            {
                var idle = current.Timing == HostUpdateTiming.WhenIdle;
                if (idle && _scheduling?.BlocksAutomaticUpdate(TimeSpan.FromMinutes(5)) == true) return null;
                return _lifecycle.BeginCompletionDrain(operationId, onlyWhenIdle: idle, drainReferences: false);
            }) ?? throw Invalid();
            _operationId = operationId; _subject = subject;
            try
            {
                if (!_drain.TryReserve() || !_drain.TryEnterEffect()) throw Invalid();
                stage = "update-prepare-handoff";
                _handoff = store.BeginHandoff(operationId, subject, _drain, cancellation, null);
                var accepted = Read(operationId, subject) ?? throw Invalid();
                var windowExit = window is null ? Task.CompletedTask : WaitForWindowAsync(window);
                _flight = Task.Run(() => CloseDesktopAsync(origin, windowExit));
                return accepted;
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

    private async Task CloseDesktopAsync(MaintenanceStartupOrigin origin, Task windowExit)
    {
        var stage = "desktop-exit";
        try
        {
            await windowExit;
            stage = "bootstrap";
            _bootstrap = MaintenanceBootstrapPayload.Prepare(_handoff ?? throw Invalid(), _lease, _database, _contracts, _roots,
                new(_contracts, _trust!.Policy), _application.ApplicationStopping);
            if (_ownedDesktop is not null)
            {
                stage = "desktop-family-exit";
                using var prepared = _resources.PrepareDesktopExit(_drain!, _handoff!.Root);
                await _ownedDesktop.ExitForMaintenanceAsync(_desktopControl!, prepared, _application.ApplicationStopping);
            }
            var handoff = _handoff ?? throw Invalid();
            stage = "helper-start";
            var bootstrap = _bootstrap ?? throw Invalid();
            _ready = new(handoff, _lease, bootstrap);
            _helper = new(origin, _ => { });
            var options = new MaintenanceEntryArguments(_instance.RuntimeRoot, _roots.HostPayloadRoot, _operationId,
                handoff.HandoffId, _ready.PipeName, _helper.Name);
            var writerId = Guid.Empty;
            // The bootstrap tree can exceed Win32's current-directory limit; maintenance uses absolute paths.
            var root = _helper.Start(bootstrap.HelperPath, options.ToArguments("maintenance-apply"), Path.GetPathRoot(bootstrap.HelperPath)!,
                _instance.InstanceId, handoff.HandoffId,
                actual => writerId = MaintenanceRegisteredActor.RegisterSuspended(handoff, _lease, bootstrap, _helper, actual), null, global::NexusPipeline.Platform.Processes.MaintenanceStartupRole.HelperBootstrap);
            await ObserveHelperAsync(root, writerId);
        }
        catch (Exception error) when (IsHandoffFailure(error))
        {
            await RecordUnhandedFailureAsync("maintenance_desktop_or_helper_not_ready", stage, error, default);
        }
    }

    private async Task ObserveHelperAsync(OwnedWorkerIdentity root, Guid writerId)
    {
        int? exitCode = null;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var ready = _ready!.WaitReadyAsync(_helper!, root, writerId, deadline.Token);
            while (!ready.IsCompleted)
            {
                if (await _helper!.AwaitRootAsync(root, TimeSpan.FromMilliseconds(100)) is not { } exit) continue;
                exitCode = exit;
                deadline.Cancel();
                Exception? readiness = null;
                try { await ready; }
                catch (OperationCanceledException) when (deadline.IsCancellationRequested) { }
                catch (Exception stopped) when (IsHandoffFailure(stopped)) { readiness = stopped; }
                throw new IOException("maintenance_helper_exited_before_ready", readiness);
            }
            await ready;
            _handedOff = true;
            _application.StopApplication();
        }
        catch (Exception error) when (IsHandoffFailure(error))
        {
            await RecordUnhandedFailureAsync("maintenance_helper_not_ready", "helper-ready", error, exitCode);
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
        if (_helper is not null && !await _helper.StopAsync(TimeSpan.FromSeconds(10))) throw Invalid();
        var operation = _subject is null ? null : Read(_operationId, _subject);
        if (operation is { State: HostUpdateState.Starting, JournalId: { } journal })
        {
            if (new JournalEffectGate(_database).Read(journal).State != EffectGateState.Unentered) throw Invalid();
            var registered = new OperationRecoveryStore(_database).ReadJournal(journal);
            if (!new OperationStateStore(_instance, _contracts).Exists(journal))
                new PayloadApplyAcceptance(_instance, _contracts, _database, _roots, null).MaterializeInitial(registered);
            var writers = new JournalWriterStore(_database);
            _ = new PreparedPayloadRecovery(new PreparedPayloadSession(_instance, journal, _contracts, _database, _roots, () =>
            {
                var actual = writers.ObserveForCurrentExecutor(journal, null);
                return new(_instance.InstanceId, journal, actual.IsComplete, actual.State);
            }, null)).Recover();
        }
        ReleaseInputs();
        if (_drain is { } drain)
        {
            if (!drain.ReleaseFinishedEffect() && !drain.TryCancel()) throw Invalid();
            _drain = null;
        }
    }

    private MaintenancePendingStore Store()
    {
        return new(_instance, _database, _lease, _resources, _contracts, _roots,
            _trust is null ? null : new(_contracts, _trust.Policy));
    }

    private void ReleaseInputs()
    {
        var cleanup = new CleanupFailures();
        cleanup.Attempt(() => { _ready?.Dispose(); _ready = null; });
        cleanup.Attempt(() => { _helper?.Dispose(); _helper = null; });
        cleanup.Attempt(() => { _bootstrap?.Dispose(); _bootstrap = null; });
        cleanup.Attempt(() => { _handoff?.Dispose(); _handoff = null; });
        cleanup.Attempt(() => { _ownedOrigin?.Dispose(); _ownedOrigin = null; });
        cleanup.Preserve(null);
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
