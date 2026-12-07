using System.Runtime.Versioning;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
internal sealed class ExtensionApplyActivation : IAsyncDisposable
{
    private readonly ExtensionActivator.ApplyReservation _inventory;
    private readonly InstalledActivation _source;
    private readonly ExtensionScope _scope;
    private readonly Task _callback;
    private bool _committed;
    private int _disposed;

    private ExtensionApplyActivation(ExtensionActivator.ApplyReservation inventory,
        InstalledActivation source, ExtensionScope scope, Task callback)
    { _inventory = inventory; _source = source; _scope = scope; _callback = callback; }

    internal Guid ActivationId => _scope.ActivationId;
    internal InstalledActivation Source => _source;

    internal static async ValueTask<ExtensionApplyActivation> PrepareAsync(ExtensionActivator.ApplyReservation inventory,
        InstalledActivation source, ContractReader contracts, ExecutionProviderRegistry? providers, InstalledPortFactory? ports)
    {
        source.RequireReservation(inventory); source.RequireBeforeCallback();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var scope = inventory.BeginCandidate(source, completion.Task);
        VerifiedProviderPackage.Prepared? provider = null;
        Task runner;
        try
        {
            if (source.ReadManifest().Execution is not null)
                provider = VerifiedProviderPackage.VerifyInstalled(source, contracts);
            runner = Task.Run(async () =>
            {
                try
                {
                    using (provider)
                    {
                        using var linked = CancellationTokenSource.CreateLinkedTokenSource(source.AcceptedCancellation, scope.Cancellation);
                        using (scope.BeginActivationUse())
                        {
                            source.RequireBeforeCallback();
                            var runtime = InstalledExtensionRuntime.Load(source, scope, contracts, providers, ports, inventory.Native);
                            await scope.OwnAsync(runtime).ConfigureAwait(false);
                            inventory.AttachRuntime(scope, runtime);
                            await runtime.ActivateAsync(scope, linked.Token, provider).ConfigureAwait(false);
                            source.RequireBeforeCallback();
                        }
                    }
                    completion.TrySetResult();
                }
                catch (Exception failure) { completion.TrySetException(failure); }
                finally { inventory.CandidateEnded(); }
            });
        }
        catch (Exception preparationFailure)
        {
            provider?.Dispose();
            completion.TrySetException(preparationFailure); Observe(completion.Task);
            await scope.DisposeAsync().ConfigureAwait(false); inventory.CandidateEnded(); throw;
        }
        Observe(runner);
        try
        {
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(5), source.AcceptedCancellation).ConfigureAwait(false);
            inventory.RequireCallbackReturned(scope);
            return new(inventory, source, scope, completion.Task);
        }
        catch (Exception activationFailure)
        {
            var cleanup = scope.DisposeAsync().AsTask(); Observe(cleanup);
            try { await Task.WhenAll(cleanup, runner).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
            catch (Exception cleanupFailure)
            { throw new AggregateException("extension_activation_cleanup_pending", activationFailure, cleanupFailure); }
            throw;
        }
    }

    internal void Publish(Action? commit = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        _inventory.PublishCandidate(_source, _scope, commit);
        _committed = true;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try
        {
            if (!_committed)
            {
                var cleanup = _scope.DisposeAsync().AsTask(); Observe(cleanup);
                try { await Task.WhenAll(cleanup, _callback).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); }
                finally { _inventory.CandidateEnded(); }
            }
        }
        finally
        {
            var release = _source.DisposeAsync().AsTask(); Observe(release);
            await release.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
    }

    private static void Observe(Task task) => _ = task.ContinueWith(static failure => { _ = failure.Exception; },
        CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
}
