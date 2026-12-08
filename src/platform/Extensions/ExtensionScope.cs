using NexusPipeline.Extensibility.Lifecycle;
using NexusPipeline.Core.Extensions;
using System.Text.Json;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Extensibility.Notifications;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using WireSubmission = NexusPipeline.Extensibility.Protocol.NotificationSubmission;
using CoreSubmission = NexusPipeline.Core.Notifications.NotificationSubmission;

namespace NexusPipeline.Platform.Extensions;

public sealed class ExtensionScope : IExtensionScope
{
    private readonly object _gate = new();
    private readonly List<IAsyncDisposable> _resources = [];
    private readonly CancellationTokenSource _cancellation = new();
    private readonly CancellationToken _token;
    private Task? _disposeTask;
    private int _uses;
    private int _cleanupFailed;
    internal bool HasCleanupFailure => Volatile.Read(ref _cleanupFailed) != 0;
    private TaskCompletionSource? _idle;
    internal ExtensionActivation Activation { get; }
    internal bool CleanupCompletedSuccessfully => Volatile.Read(ref _disposeTask)?.IsCompletedSuccessfully == true;
    private readonly Action<ExtensionScope>? _stopped;

    public ExtensionScope(string extensionId) : this(extensionId, null) { }

    internal ExtensionScope(string extensionId, Action<ExtensionScope>? stopped)
    {
        _stopped = stopped;
        Activation = new(extensionId);
        _token = _cancellation.Token;
    }

    public CancellationToken Cancellation => _token;
    public bool IsPublished => Activation.IsPublished;
    public Guid ActivationId => Activation.ActivationId;
    internal void Publish() => Activation.Publish();

    internal IDisposable BeginUse()
    {
        lock (_gate)
        {
            if (_disposeTask is not null || !Activation.IsAccepting || !Activation.IsPublished)
                throw new IOException("extension_activation_not_published");
            return BeginUseLocked();
        }
    }

    internal IDisposable BeginActivationUse()
    {
        lock (_gate)
        {
            if (_disposeTask is not null || !Activation.IsAccepting || Activation.IsPublished)
                throw new IOException("extension_activation_not_pending");
            return BeginUseLocked();
        }
    }

    private IDisposable BeginUseLocked()
    {
        if (_uses == 0) _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _uses = checked(_uses + 1);
        return new Use(this);
    }

    private sealed class Use(ExtensionScope owner) : IDisposable
    {
        private ExtensionScope? _owner = owner;
        public void Dispose()
        {
            var owner = Interlocked.Exchange(ref _owner, null);
            if (owner is null) return;
            lock (owner._gate)
            {
                owner._uses--;
                if (owner._uses == 0) owner._idle!.TrySetResult();
            }
        }
    }

    public async ValueTask OwnAsync(IAsyncDisposable resource)
    {
        ArgumentNullException.ThrowIfNull(resource);
        lock (_gate)
        {
            if (_disposeTask is null)
            {
                _resources.Add(resource);
                return;
            }
        }
        await resource.DisposeAsync().ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        TaskCompletionSource completion;
        IAsyncDisposable[] resources;
        Task inflight;
        lock (_gate)
        {
            if (_disposeTask is not null)
                return new ValueTask(_disposeTask);
            completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Activation.Revoke();
            _disposeTask = completion.Task;
            resources = _resources.ToArray();
            _resources.Clear();
            inflight = _idle?.Task ?? Task.CompletedTask;
        }
        _ = DisposeResourcesAsync(resources, inflight, completion);
        return new ValueTask(completion.Task);
    }

    private async Task DisposeResourcesAsync(IAsyncDisposable[] resources, Task inflight, TaskCompletionSource completion)
    {
        var failures = new List<Exception>();
        try { _cancellation.Cancel(); }
        catch (Exception exception) { Volatile.Write(ref _cleanupFailed, 1); failures.Add(exception); }
        await inflight.ConfigureAwait(false);
        foreach (var resource in resources.Reverse())
        {
            try { await resource.DisposeAsync().ConfigureAwait(false); }
            catch (Exception exception) { Volatile.Write(ref _cleanupFailed, 1); failures.Add(exception); }
        }
        _cancellation.Dispose();
        if (failures.Count == 0)
        {
            try { _stopped?.Invoke(this); }
            catch (Exception exception) { failures.Add(exception); }
        }
        if (failures.Count > 0)
            completion.TrySetException(new AggregateException("Extension cleanup failed", failures));
        else
            completion.TrySetResult();
    }
}

public sealed class NotificationSubmissionPort : INotificationSubmissionPort
{
    private readonly ExtensionScope _scope;
    private readonly INotificationSubmissionAuthorization _authorization;
    private readonly INotificationSubmissionQueue _queue;
    private readonly bool _declared;

    public NotificationSubmissionPort(ExtensionManifest manifest, ExtensionScope scope, INotificationSubmissionAuthorization authorization,
        INotificationSubmissionQueue queue, ContractReader reader)
    {
        var admitted = new ExtensionManifestAdmission(reader).ReadCurrent(JsonSerializer.SerializeToUtf8Bytes(manifest), scope.Activation.ExtensionId);
        _scope = scope; _authorization = authorization; _queue = queue;
        _declared = admitted.Capabilities.Contains("notification.submit", StringComparer.Ordinal);
    }

    public async ValueTask<NotificationAcceptance> SubmitAsync(WireSubmission submission, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _scope.Cancellation.ThrowIfCancellationRequested();
        if (!_scope.IsPublished) throw new UnauthorizedAccessException("extension_activation_not_published");
        if (!_declared) throw new UnauthorizedAccessException("notification_submit_capability_required");
        if (submission is null || submission.Format != "nexus.notification.submission" || submission.Version != 1 ||
            !Guid.TryParseExact(submission.OperationId, "D", out var operation) ||
            !ControlRequestJson.Text(submission.Title, 1, 200) || !ControlRequestJson.Text(submission.Body, 1, 4000))
            throw ControlRequestJson.Invalid();
        var notificationIds = ScheduledInvocationWire.ReadIds(submission.NotificationTaskIds, 99);
        if (notificationIds.IsEmpty) throw ControlRequestJson.Invalid();
        var intent = new CoreSubmission(_scope.Activation.ExtensionId, ScheduledInvocationWire.FromWire(submission.Invocation),
            operation, notificationIds, submission.Title, submission.Body);
        _authorization.AssertAllowed(intent);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _scope.Cancellation);
        var acceptance = await _queue.AcceptAsync(intent, linked.Token).ConfigureAwait(false);
        if (acceptance.OperationId != intent.OperationId || acceptance.AcceptanceId == Guid.Empty)
            throw new IOException("notification_queue_acceptance_unbound");
        return new(acceptance.OperationId, acceptance.AcceptanceId, acceptance.IsNew);
    }
}
