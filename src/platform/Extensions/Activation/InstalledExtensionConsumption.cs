using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Core.Scheduling;
using NexusPipeline.Extensibility.Lifecycle;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
internal sealed class InstalledExtensionConsumption(InstanceLease lease, ExtensionActivator activator,
    ResourceLeaseManager resources, ExtensionScope scope, InstalledConsumptionFacts facts)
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
        RequireCurrent(null);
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
                return new(this, invocation.Root, usage, borrow, invocation, null, true, null, default, default, null, default, false, null);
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
        var installation = acceptedUse is null ? facts.BorrowReadLease() : null;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(invocationCancellation, scope.Cancellation);
        using var invocation = new Use(this, actualRoot, usage, parent: acceptedUse, invocationCheck: requireInvocation, ownsRoot: false,
            subjectId: subjectId, clientId: clientId, frontendOperationId: frontendOperationId, work: work, callbackLifetime: lifetime.Token,
            isDesktopCall: isDesktopCall, installation: installation, borrow: null);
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
        var installation = facts.BorrowReadLease();
        RequireCurrent(installation);
        return new(this, root, usage, installation: installation, borrow: null, parent: null, invocationCheck: null, ownsRoot: true, subjectId: null, clientId: default, frontendOperationId: default, work: null, callbackLifetime: default, isDesktopCall: false);
    }

    private void RequireCurrent(InstallationReadLease? installation)
    {
        RequirePublication();
        RequireEvidence(installation);
    }

    private void RequirePublication()
    {
        if (_projecting.Value) throw new UnauthorizedAccessException("work_identity_ports_forbidden");
        lease.VerifyHeld(lease.Instance);
        scope.Cancellation.ThrowIfCancellationRequested();
        if (!activator.IsPublished(scope.Activation.ExtensionId, scope.ActivationId))
            throw new IOException("extension_consumption_activation_unavailable");
    }

    private void RequireEvidence(InstallationReadLease? installation)
    {
        if (installation is null) facts.RequireCurrent();
        else installation.RequireCurrent();
    }

    internal sealed class Use(InstalledExtensionConsumption owner, ResourceOperationLease root, IDisposable usage,
        ResourceOperationBorrow? borrow, Use? parent, Action? invocationCheck, bool ownsRoot,
        string? subjectId, Guid? clientId, Guid? frontendOperationId, IInstalledWork? work,
        CancellationToken callbackLifetime, bool isDesktopCall, InstallationReadLease? installation) : IDisposable
    {
        private int _disposed;
        internal ResourceOperationLease Root => root;
        internal bool BelongsTo(InstalledExtensionConsumption expected, ResourceOperationLease expectedRoot) =>
            ReferenceEquals(owner, expected) && ReferenceEquals(root, expectedRoot);
        private InstallationReadLease? Installation => installation ?? parent?.Installation;
        internal string? SubjectId { get; } = subjectId ?? parent?.SubjectId;
        internal Guid? ClientId { get; } = clientId ?? parent?.ClientId;
        internal Guid? FrontendOperationId { get; } = frontendOperationId ?? parent?.FrontendOperationId;
        internal bool IsDesktopCall { get; } = isDesktopCall || (parent?.IsDesktopCall ?? false);
        internal IInstalledWork? Work { get; } = work ?? parent?.Work;
        internal CancellationToken CallbackLifetime { get; } = callbackLifetime.CanBeCanceled ? callbackLifetime : parent?.CallbackLifetime ?? default;
        internal void RequireCurrent()
        {
            using var paths = Installation?.ProtectPaths();
            if (Work is null)
            {
                RequireHeld();
                owner.RequireEvidence(Installation);
                return;
            }
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            CallbackLifetime.ThrowIfCancellationRequested();
            if (!root.IsActive) throw new IOException("extension_consumption_resources_unavailable");
            borrow?.VerifyHeld(); parent?.RequireCurrent(); invocationCheck?.Invoke();
            Work?.RequireCurrent();
            owner.RequireCurrent(Installation);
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
    Task writerReleased, Action publishCurrent) : IExtensionActivation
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
        publishCurrent();
        using var use = await consumption.BeginAsync(scope.Cancellation).ConfigureAwait(false);
        use.RequireCurrent();
    }
}
