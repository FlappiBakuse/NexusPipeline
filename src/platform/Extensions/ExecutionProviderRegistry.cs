using System.Runtime.Versioning;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;

namespace NexusPipeline.Platform.Extensions;

public sealed class ExecutionProviderRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Registration> _registrations = new(StringComparer.Ordinal);

    private readonly Dictionary<Guid, RetainedEntry> _retained = [];
    private readonly CancellationTokenSource _monitorStopping = new();
    private readonly Dictionary<Guid, Task> _monitors = [];
    internal int RetainedCount { get { lock (_gate) return _retained.Count; } }

    private void ReserveRetained(Guid id)
    {
        lock (_gate)
        {
            if (_retained.Count >= JournalCapacityLimits.MaximumOwnedJobs || !_retained.TryAdd(id, new(null, false)))
                throw new IOException("execution_provider_retained_capacity");
        }
    }

    private void ReleaseReservation(Guid id, bool onlyUnclaimed)
    {
        lock (_gate) if (_retained.TryGetValue(id, out var value) && value.Live is null && (!onlyUnclaimed || !value.Claimed)) _retained.Remove(id);
    }

    [SupportedOSPlatform("windows")]
    private void KeepRetained(ProviderLauncherLifetime lifetime)
    {
        lock (_gate)
        {
            if (!_retained.TryGetValue(lifetime.Id, out var prior) || prior.Live is not null && !ReferenceEquals(prior.Live, lifetime))
                throw new IOException("execution_provider_retained_owner_unbound");
            _retained[lifetime.Id] = new(lifetime, true);
            if (!_monitors.ContainsKey(lifetime.Id))
                _monitors.Add(lifetime.Id, Task.Run(() => MonitorRetainedAsync(lifetime)));
        }
    }

    [SupportedOSPlatform("windows")]
    private async Task MonitorRetainedAsync(ProviderLauncherLifetime lifetime)
    {
        var id = lifetime.Id;
        try
        {
            await lifetime.WaitForEndAsync(_monitorStopping.Token).ConfigureAwait(false);
            lock (_gate) _retained.Remove(id);
        }
        catch (OperationCanceledException) when (_monitorStopping.IsCancellationRequested) { }
        finally { lock (_gate) _monitors.Remove(id); }
    }

    public async Task StopMonitorAsync()
    {
        _monitorStopping.Cancel();
        Task[] pending; lock (_gate) pending = _monitors.Values.ToArray();
        await Task.WhenAll(pending).ConfigureAwait(false);
    }


    [SupportedOSPlatform("windows")]
    internal IAsyncDisposable Register(ExtensionScope scope, VerifiedProviderPackage package)
    {
        if (scope.Activation.ExtensionId != package.Manifest.ExtensionId)
            throw new IOException("execution_provider_activation_unbound");
        lock (_gate)
        {
            if (!scope.Activation.IsAccepting) throw new IOException("execution_provider_activation_revoked");
            if (_registrations.Count >= 256) throw new IOException("execution_provider_registration_limit");
            var registration = new Registration(this, scope.Activation, scope.Cancellation, package);
            if (!_registrations.TryAdd(scope.Activation.ExtensionId, registration))
                throw new IOException("execution_provider_already_registered");
            return registration;
        }
    }

    [SupportedOSPlatform("windows")]
    internal PreparedExecutionProvider Acquire(string extensionId)
    {
        Registration registration;
        lock (_gate)
        {
            if (!_registrations.TryGetValue(extensionId, out registration!) || !registration.Activation.IsPublished)
                throw new IOException("execution_extension_provider_unavailable");
        }
        var held = registration.Package.Hold();
        var retainedId = registration.Package.Declaration.Launcher is null ? Guid.Empty : Guid.NewGuid();
        try
        {
            Require(registration);
            if (retainedId != Guid.Empty) ReserveRetained(retainedId);
            return new(this, registration, held, retainedId);
        }
        catch { if (retainedId != Guid.Empty) ReleaseReservation(retainedId, false); held.Dispose(); throw; }
    }

    [SupportedOSPlatform("windows")]
    private void Require(Registration registration)
    {
        RequireRegistered(registration);
        registration.Package.RequireConsumptionEligibility();
        RequireRegistered(registration);
    }

    private void RequireRegistered(Registration registration)
    {
        lock (_gate)
            if (!registration.Activation.IsPublished || registration.Token.IsCancellationRequested ||
                !_registrations.TryGetValue(registration.Activation.ExtensionId, out var current) || !ReferenceEquals(current, registration))
                throw new IOException("execution_provider_activation_revoked");
    }

    private void Remove(Registration registration)
    {
        lock (_gate)
            if (_registrations.TryGetValue(registration.Activation.ExtensionId, out var current) && ReferenceEquals(current, registration))
                _registrations.Remove(registration.Activation.ExtensionId);
    }

    private sealed record RetainedEntry(ProviderLauncherLifetime? Live, bool Claimed);

    internal sealed class Registration(ExecutionProviderRegistry owner, ExtensionActivation activation,
        CancellationToken token, VerifiedProviderPackage package) : IAsyncDisposable
    {
        internal ExtensionActivation Activation { get; } = activation;
        internal CancellationToken Token { get; } = token;
        internal VerifiedProviderPackage Package { get; } = package;
        public ValueTask DisposeAsync() { owner.Remove(this); return ValueTask.CompletedTask; }
    }

    internal sealed class PreparedExecutionProvider : IDisposable
    {
        private readonly ExecutionProviderRegistry _owner;
        private readonly Registration _registration;
        private readonly object _gate = new();
        private IDisposable? _held;
        private int _uses;
        private bool _disposed;
        internal Guid RetainedReservationId { get; }
        internal Guid ActivationId => _registration.Activation.ActivationId;
        internal string ExtensionId => _registration.Activation.ExtensionId;
        internal CancellationToken Cancellation => _registration.Token;
        [SupportedOSPlatform("windows")]
        internal VerifiedProviderPackage Package => Use(package => package);

        internal PreparedExecutionProvider(ExecutionProviderRegistry owner, Registration registration, IDisposable held, Guid retainedId)
        { _owner = owner; _registration = registration; _held = held; RetainedReservationId = retainedId; }

        [SupportedOSPlatform("windows")]
        internal T Use<T>(Func<VerifiedProviderPackage, T> action)
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _uses++;
            }
            try
            {
                _owner.RequireRegistered(_registration);
                _registration.Package.RequireConsumptionEligibility();
                _owner.RequireRegistered(_registration);
                return action(_registration.Package);
            }
            finally
            {
                IDisposable? release = null;
                lock (_gate) if (--_uses == 0 && _disposed) release = Interlocked.Exchange(ref _held, null);
                release?.Dispose();
            }
        }

        [SupportedOSPlatform("windows")]
        internal void ClaimRetainedReservation() => Use(_ =>
        {
            lock (_owner._gate)
            {
                if (RetainedReservationId == Guid.Empty || !_owner._retained.TryGetValue(RetainedReservationId, out var entry) ||
                    entry.Live is not null || entry.Claimed) throw new IOException("execution_provider_retained_owner_unbound");
                _owner._retained[RetainedReservationId] = entry with { Claimed = true };
            }
            return true;
        });
        internal void ReleaseRetainedReservation(Guid id) => _owner.ReleaseReservation(id, false);
        [SupportedOSPlatform("windows")]
        internal void KeepRetained(ProviderLauncherLifetime lifetime)
        {
            if (lifetime.Id != RetainedReservationId)
                throw new IOException("execution_provider_retained_owner_unbound");
            _owner.KeepRetained(lifetime);
        }

        public void Dispose()
        {
            IDisposable? release = null;
            lock (_gate)
            {
                _disposed = true;
                if (_uses == 0) release = Interlocked.Exchange(ref _held, null);
            }
            if (RetainedReservationId != Guid.Empty) _owner.ReleaseReservation(RetainedReservationId, onlyUnclaimed: true);
            release?.Dispose();
        }
    }
}
