using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Extensibility.Scheduling;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Core.Scheduling;
using NexusPipeline.Extensibility.Lifecycle;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
internal sealed class InstalledExtensionConsumption(InstanceLease lease, ExtensionActivator activator,
    ResourceLeaseManager resources, ExtensionScope scope, Action requireInstallation)
{
    private readonly AsyncLocal<Use?> _invocation = new();
    private readonly AsyncLocal<bool> _projecting = new();
    internal string SubjectId => _invocation.Value?.SubjectId ?? "extension:" + scope.Activation.ExtensionId;
    internal Guid? ClientId => _invocation.Value?.ClientId;
    internal Guid? FrontendOperationId => _invocation.Value?.FrontendOperationId;
    internal bool IsDesktopCall => _invocation.Value?.IsDesktopCall ?? false;
    internal IInstalledWork? Work => _invocation.Value?.Work;
    internal CancellationToken CallbackLifetime => _invocation.Value?.CallbackLifetime ?? scope.Cancellation;

    internal T ProjectIdentity<T>(Func<T> projection)
    {
        RequireCurrent();
        try { _projecting.Value = true; return projection(); }
        finally { _projecting.Value = false; }
    }

    internal async ValueTask<Use> BeginAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_invocation.Value is not null) return Begin();
        lease.RequireExtensionActivator(activator, resources);
        var usage = scope.BeginUse();
        ResourceOperationLease? root = null;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, scope.Cancellation);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var operation = Guid.NewGuid();
            ResourceClaim[] claims = [new("extension:" + scope.Activation.ExtensionId, ResourceClaimMode.Reference)];
            // Recovery publication temporarily closes admission while verifying otherwise live installations.
            var admission = await resources.AcquireAsync(operation, claims, deadline.Token, lease.PublishExecution).ConfigureAwait(false);
            root = admission.Lease
                ?? throw new IOException("extension_consumption_resources_unavailable");
            return OpenUse(root, usage);
        }
        catch { root?.Dispose(); usage.Dispose(); throw; }
    }

    internal Use Begin()
    {
        lease.RequireExtensionActivator(activator, resources);
        var usage = scope.BeginUse();
        ResourceOperationLease? root = null;
        ResourceOperationBorrow? borrow = null;
        try
        {
            if (_invocation.Value is { } invocation)
            {
                invocation.RequireCurrent();
                borrow = invocation.Root.Borrow(resources, invocation.Root.OperationId,
                    [new("extension:" + scope.Activation.ExtensionId, ResourceClaimMode.Reference)]);
                return new(this, invocation.Root, usage, borrow, invocation, null, true, null, default, default, null, default, false);
            }
            root = resources.TryAcquire(Guid.NewGuid(),
                [new("extension:" + scope.Activation.ExtensionId, ResourceClaimMode.Reference)]).Lease
                ?? throw new IOException("extension_consumption_resources_unavailable");
            return OpenUse(root, usage);
        }
        catch { borrow?.Dispose(); root?.Dispose(); usage.Dispose(); throw; }
    }

    internal async ValueTask<T> InvokeAcceptedAsync<T>(ResourceOperationLease actualRoot, Action requireInvocation,
        Func<ValueTask<T>> callback, string? subjectId, Guid? clientId, Guid? frontendOperationId, IInstalledWork? work,
        CancellationToken invocationCancellation, bool isDesktopCall, Use? acceptedUse)
    {
        lease.RequireExtensionActivator(activator, resources);
        if (acceptedUse is not null && !acceptedUse.BelongsTo(this, actualRoot))
            throw new IOException("extension_consumption_invocation_unbound");
        using var held = actualRoot.Borrow(resources, actualRoot.OperationId,
            [new("extension:" + scope.Activation.ExtensionId, ResourceClaimMode.Reference)]);
        using var usage = scope.BeginUse();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(invocationCancellation, scope.Cancellation);
        using var invocation = new Use(this, actualRoot, usage, parent: acceptedUse, invocationCheck: requireInvocation, ownsRoot: false,
            subjectId: subjectId, clientId: clientId, frontendOperationId: frontendOperationId, work: work, callbackLifetime: lifetime.Token,
            isDesktopCall: isDesktopCall, borrow: null);
        invocation.RequireCurrent();
        var previous = _invocation.Value;
        try
        {
            _invocation.Value = invocation;
            var result = await callback().ConfigureAwait(false);
            invocation.RequireCurrent();
            return result;
        }
        finally { try { lifetime.Cancel(); } finally { _invocation.Value = previous; } }
    }

    private Use OpenUse(ResourceOperationLease root, IDisposable usage)
    {
        RequireCurrent();
        return new(this, root, usage, borrow: null, parent: null, invocationCheck: null, ownsRoot: true, subjectId: null, clientId: default, frontendOperationId: default, work: null, callbackLifetime: default, isDesktopCall: false);
    }

    private void RequireCurrent()
    {
        RequirePublication();
        requireInstallation();
    }

    private void RequirePublication()
    {
        if (_projecting.Value) throw new UnauthorizedAccessException("work_identity_ports_forbidden");
        lease.VerifyHeld(lease.Instance);
        scope.Cancellation.ThrowIfCancellationRequested();
        if (!activator.IsPublished(scope.Activation.ExtensionId, scope.ActivationId))
            throw new IOException("extension_consumption_activation_unavailable");
    }

    internal sealed class Use(InstalledExtensionConsumption owner, ResourceOperationLease root, IDisposable usage,
        ResourceOperationBorrow? borrow, Use? parent, Action? invocationCheck, bool ownsRoot,
        string? subjectId, Guid? clientId, Guid? frontendOperationId, IInstalledWork? work,
        CancellationToken callbackLifetime, bool isDesktopCall) : IDisposable
    {
        private int _disposed;
        internal ResourceOperationLease Root => root;
        internal bool BelongsTo(InstalledExtensionConsumption expected, ResourceOperationLease expectedRoot) =>
            ReferenceEquals(owner, expected) && ReferenceEquals(root, expectedRoot);
        internal string? SubjectId { get; } = subjectId ?? parent?.SubjectId;
        internal Guid? ClientId { get; } = clientId ?? parent?.ClientId;
        internal Guid? FrontendOperationId { get; } = frontendOperationId ?? parent?.FrontendOperationId;
        internal bool IsDesktopCall { get; } = isDesktopCall || (parent?.IsDesktopCall ?? false);
        internal IInstalledWork? Work { get; } = work ?? parent?.Work;
        internal CancellationToken CallbackLifetime { get; } = callbackLifetime.CanBeCanceled ? callbackLifetime : parent?.CallbackLifetime ?? default;
        internal void RequireCurrent()
        {
            RequireHeld();
            Work?.RequireCurrent();
            owner.RequireCurrent();
        }
        private void RequireHeld()
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            CallbackLifetime.ThrowIfCancellationRequested();
            if (!root.IsActive) throw new IOException("extension_consumption_resources_unavailable");
            borrow?.VerifyHeld();
            parent?.RequireHeld();
            invocationCheck?.Invoke();
            owner.RequirePublication();
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try
            {
                if (borrow is null) { if (ownsRoot) root.Dispose(); } else borrow.Dispose();
            }
            finally { usage.Dispose(); }
        }
    }
}

internal interface IInstalledWork
{
    AcceptedExecutionRun Activity { get; }
    Guid OperationId { get; }
    FrozenScheduledInvocation FrozenInvocation { get; }
    Guid TaskId { get; }
    string ProviderId { get; }
    string RequireIdentity();
    Core.Secrets.SecretValue ProjectIdentity(string field, Core.Secrets.SecretValue material);
    bool CanRotateIdentity(string field, Core.Secrets.SecretValue before, Core.Secrets.SecretValue after);
    long TaskRevision { get; }
    DateOnly LocalDate { get; }
    string TimeZoneId { get; }
    void RequireCurrent();
}

[SupportedOSPlatform("windows")]
internal sealed class InstalledActivationPort(InstalledExtensionConsumption consumption, ExtensionScope scope,
    Task writerReleased) : IExtensionActivation
{
    private readonly object _gate = new();
    private Task? _ready;

    public ValueTask WaitReadyAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Task ready;
        lock (_gate)
        {
            if (_ready is null)
            {
                using (ExecutionContext.SuppressFlow()) _ready = Task.Run(PrepareAsync);
                _ = _ready.ContinueWith(static fault => { _ = fault.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            ready = _ready;
        }
        return new(ready.WaitAsync(cancellationToken));
    }

    private async Task PrepareAsync()
    {
        await writerReleased.WaitAsync(scope.Cancellation).ConfigureAwait(false);
        scope.Cancellation.ThrowIfCancellationRequested();
        using var lifetime = scope.BeginUse();
        using var use = await consumption.BeginAsync(scope.Cancellation).ConfigureAwait(false);
        use.RequireCurrent();
    }
}

[SupportedOSPlatform("windows")]
internal class InstalledManualWork(IManualWorkHandler handler, InstalledExtensionConsumption consumption,
    PersistentScheduleService scheduling, ExtensionScope scope) : IManualWorkHandler
{
    public string? IdentityVersion => handler.IdentityVersion;
    public Extensibility.Secrets.SecretDraft ProjectIdentity(string field, Extensibility.Secrets.SecretDraft material) =>
        consumption.ProjectIdentity(() => handler.ProjectIdentity(field, material));
    public bool CanRotateIdentity(string field, Extensibility.Secrets.SecretDraft before, Extensibility.Secrets.SecretDraft after) =>
        consumption.ProjectIdentity(() => handler.CanRotateIdentity(field, before, after));
    internal static IManualWorkHandler Create(IManualWorkHandler handler, InstalledExtensionConsumption consumption,
        PersistentScheduleService scheduling, ExtensionScope scope) => handler is IScheduledWorkPlanningHandler planning
        ? new Combined(handler, consumption, scheduling, scope, new InstalledSchedulePort.Planning(consumption, planning, scheduling, scope))
        : new InstalledManualWork(handler, consumption, scheduling, scope);

    public async ValueTask<NexusPipeline.Extensibility.Protocol.ManualWorkTask?> ReadTaskAsync(Guid taskId, CancellationToken cancellationToken)
    {
        using var use = await consumption.BeginAsync(cancellationToken).ConfigureAwait(false);
        var task = await handler.ReadTaskAsync(taskId, cancellationToken).ConfigureAwait(false);
        use.RequireCurrent(); return task;
    }

    public async ValueTask<ScheduledWorkResult> ExecuteAsync(ScheduledInvocation invocation, CancellationToken cancellationToken)
    {
        using var use = consumption.Begin();
        var result = await handler.ExecuteAsync(invocation, cancellationToken).ConfigureAwait(false);
        use.RequireCurrent(); return result;
    }

    public async ValueTask<ScheduledWorkResult> ExecuteManualAsync(ManualWorkInvocation invocation, CancellationToken cancellationToken)
    {
        var accepted = scheduling.PrepareManualCallback(scope, invocation);
        var root = accepted.AcquireRoot();
        try
        {
            return await consumption.InvokeAcceptedAsync(root, accepted.RequireCurrent,
                () => handler.ExecuteManualAsync(accepted.Invocation, cancellationToken), work: accepted,
                invocationCancellation: cancellationToken, subjectId: null, clientId: default, frontendOperationId: default, isDesktopCall: false, acceptedUse: null).ConfigureAwait(false);
        }
        finally { root.Dispose(); await root.WhenReleased.ConfigureAwait(false); }
    }

    private sealed class Combined : InstalledManualWork, IScheduledWorkPlanningHandler
    {
        private readonly IScheduledWorkPlanningHandler _planning;
        internal Combined(IManualWorkHandler handler, InstalledExtensionConsumption consumption, PersistentScheduleService scheduling,
            ExtensionScope scope, IScheduledWorkPlanningHandler planning) : base(handler, consumption, scheduling, scope) { _planning = planning; }
        public ValueTask<NexusPipeline.Extensibility.Protocol.ScheduledWorkPlans> ReadPlansAsync(CancellationToken cancellationToken) => _planning.ReadPlansAsync(cancellationToken);
        public ValueTask<ScheduledWorkResult> ExecutePlannedAsync(ScheduledPlannedInvocation invocation, CancellationToken cancellationToken) =>
            _planning.ExecutePlannedAsync(invocation, cancellationToken);
    }
}
