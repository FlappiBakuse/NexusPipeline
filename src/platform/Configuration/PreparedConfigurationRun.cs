using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

public sealed record PreparedRunConfiguration(ConfigurationAddress Address, FrozenConfigurationExchange Plan, BlobReference Reference);

public sealed class PreparedConfigurationRun : IDisposable
{
    private readonly object _gate = new();
    private List<IDisposable>? _held;
    private readonly ResourceOperationBorrow _borrow;
    private readonly IReadOnlyList<PreparedRunConfiguration> _resources;
    internal RuntimeInstance Instance { get; }
    internal Guid RunId { get; }
    public Guid OwnerOperationId { get; }
    public ConfigurationRunRequest Request { get; }

    internal PreparedConfigurationRun(RuntimeInstance instance, Guid runId, Guid ownerOperationId, ConfigurationRunRequest request,
        ResourceOperationBorrow borrow, List<PreparedConfigurationPlan> plans, List<IDisposable> held)
    {
        Instance = instance; RunId = runId; OwnerOperationId = ownerOperationId; Request = request; _borrow = borrow; _held = held;
        _resources = Array.AsReadOnly(plans.Select((plan, index) => new PreparedRunConfiguration(request.Resources[index].Target.Address, plan.Plan, plan.Reference)).ToArray());
    }

    public T Use<T>(Func<IReadOnlyList<PreparedRunConfiguration>, T> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_held is null, this);
            return _borrow.Use(() => action(_resources));
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            var held = _held; _held = null;
            if (held is null) return;
            for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose();
        }
    }
}

public sealed class PreparedConfigurationBatch : IDisposable
{
    private readonly object _gate = new();
    private List<PreparedConfigurationRevision>? _items;
    internal ConfigurationRevisionBatch Batch { get; }
    internal Guid InstanceId { get; }
    internal string RuntimeRoot { get; }

    internal PreparedConfigurationBatch(RuntimeInstance instance, ConfigurationRevisionBatch batch, List<PreparedConfigurationRevision> items)
    { InstanceId = instance.InstanceId; RuntimeRoot = instance.RuntimeRoot; Batch = batch; _items = items; }

    internal T Use<T>(Func<ConfigurationRevisionBatch, IReadOnlyList<BlobReference>, T> action)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_items is null, this);
            var manifests = _items.Select(item => item.Use((_, manifest) => manifest)).ToArray();
            return action(Batch, manifests);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_items is null) return;
            for (var index = _items.Count - 1; index >= 0; index--) _items[index].Dispose();
            _items = null;
        }
    }
}

public sealed class PreparedConfigurationRevision : IDisposable
{
    private readonly object _gate = new();
    private readonly ConfigurationRevisionChange _change;
    private readonly BlobReference _manifest;
    private List<IDisposable>? _held;
    internal Guid InstanceId { get; }
    internal string RuntimeRoot { get; }

    internal PreparedConfigurationRevision(RuntimeInstance instance, ConfigurationRevisionChange change, BlobReference manifest, List<IDisposable> held)
    { InstanceId = instance.InstanceId; RuntimeRoot = instance.RuntimeRoot; _change = change; _manifest = manifest; _held = held; }

    internal T Use<T>(Func<ConfigurationRevisionChange, BlobReference, T> action)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_held is null, this);
            return action(_change, _manifest);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_held is null) return;
            for (var index = _held.Count - 1; index >= 0; index--) _held[index].Dispose();
            _held = null;
        }
    }
}

public sealed class PreparedRunState : IDisposable
{
    private List<Stream>? _held;
    private readonly FrozenRunState _state;
    private readonly BlobReference _reference;
    internal PreparedRunState(FrozenRunState state, BlobReference reference, List<Stream> held)
    { _state = state; _reference = reference; _held = held; }

    public FrozenRunState State
    { get { ObjectDisposedException.ThrowIf(Volatile.Read(ref _held) is null, this); return _state; } }
    public BlobReference Reference
    { get { ObjectDisposedException.ThrowIf(Volatile.Read(ref _held) is null, this); return _reference; } }

    public void Dispose()
    {
        var held = Interlocked.Exchange(ref _held, null);
        if (held is null) return;
        for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose();
    }
}
