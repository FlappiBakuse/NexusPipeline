using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Emulation;
using NexusPipeline.Platform.Media;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed record MuMuDiscoveryMapping(string Endpoint, long Index, string ManagerImageSha256, string? ScreenshotTool);
internal sealed record MuMuEndpointMapping(Guid InstanceId, string Endpoint, long Index, string ManagerImageSha256);

[SupportedOSPlatform("windows")]
internal sealed class PreparedMuMuDiscovery : IDisposable
{
    private readonly object _gate = new();
    private readonly RuntimeInstance _instance;
    private readonly InstanceLease _lease;
    private readonly ResourceOperationLease _resources;
    private readonly List<IDisposable> _held = [];
    private readonly ExecutionValuesInterpreterImage _manager;
    private readonly string _endpoint;
    private readonly string? _screenshotTool;
    private MuMuDiscoveryMapping? _mapping;
    private bool _started, _running, _disposed;

    private PreparedMuMuDiscovery(RuntimeInstance instance, InstanceLease lease,
        ResourceOperationLease resources, ExecutionValuesInterpreterImage manager, string endpoint, string? screenshotTool)
    {
        _instance = instance; _lease = lease; _screenshotTool = screenshotTool;
        _resources = resources; _manager = manager; _endpoint = endpoint;
    }

    internal static PreparedMuMuDiscovery Prepare(RuntimeInstance instance, InstanceLease lease,
        ResourceLeaseManager resources, string managerPath, string endpoint, string? screenshotTool = null)
    {
        lease.VerifyHeld(instance);
        var normalized = ExecutionAndroidCommands.Endpoint(endpoint);
        if (!new Uri("http://" + normalized).IsLoopback) throw new IOException("execution_mumu_loopback_required");
        var manager = ExecutionHookImages.Capture(managerPath, runtime: true, inputs: null);
        var directory = Path.GetDirectoryName(manager.Path)!;
        var files = manager.RuntimeFiles.Select(file => Path.GetFullPath(Path.Combine(directory, file.RelativePath))).Prepend(manager.Path);
        var claims = PhysicalResourceAdmission.Merge(files.SelectMany(path => PhysicalResourceAdmission.Read(path, ResourceClaimMode.Reference, true))
            .Concat(PhysicalResourceAdmission.Read(directory, ResourceClaimMode.Reference, includeDescendants: false))
            .Concat(TargetResourceKeys.Android(normalized, ResourceClaimMode.Reference))
            .Append(new("runtime:payloads", ResourceClaimMode.Reference)));
        var admission = resources.TryAcquire(Guid.NewGuid(), claims).Lease ?? throw new IOException("execution_mumu_discovery_resources_unavailable");
        var discovery = new PreparedMuMuDiscovery(instance, lease, admission, manager, normalized, screenshotTool);
        try { PlanInputLease.AcquireImage(manager, discovery._held); return discovery; }
        catch { discovery.Dispose(); throw; }
    }

    internal ExecutionValuesInterpreterImage ReadManager() => _manager with { RuntimeFiles = _manager.RuntimeFiles.ToArray() };

    internal async Task DiscoverAsync(TimeSpan timeout, CancellationToken cancellation)
    {
        if (timeout <= TimeSpan.Zero || timeout > TimeSpan.FromMinutes(1)) throw new ArgumentOutOfRangeException(nameof(timeout));
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started) throw new IOException("execution_mumu_discovery_already_attempted");
            _started = _running = true;
        }
        try
        {
            _lease.VerifyHeld(_instance);
            cancellation.ThrowIfCancellationRequested();
            var stdout = await ReadManagerOutputAsync(timeout, cancellation).ConfigureAwait(false);
            var index = int.Parse(MuMuInfoParser.Parse(stdout, _endpoint), CultureInfo.InvariantCulture);
            _mapping = new(_endpoint, index, _manager.Sha256, _screenshotTool);
        }
        finally
        {
            try { _resources.Dispose(); }
            finally { lock (_gate) _running = false; }
        }
    }

    private async Task<string> ReadManagerOutputAsync(TimeSpan timeout, CancellationToken cancellation)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(timeout);
        var result = await OwnedCaptureCommand.RunAsync(_manager, ExecutionAndroidCommands.MuMuInfo.ToArray(),
            _instance.InstanceId, _resources.OperationId, 2 * 1024 * 1024, 2 * 1024 * 1024, 10000,
            (_, _) => deadline.Token.ThrowIfCancellationRequested(), deadline.Token).ConfigureAwait(false);
        if (result.ExitCode != 0) throw new IOException("execution_mumu_info_failed");
        return new UTF8Encoding(false, true).GetString(result.StandardOutput);
    }

    internal T Use<T>(string endpoint, ExecutionValuesInterpreterImage manager, Func<MuMuDiscoveryMapping, T> callback)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _lease.VerifyHeld(_instance);
            if (_running || _mapping is not { } mapping || endpoint != _endpoint || !EmulatorTargetProof.Same(manager, _manager))
                throw new IOException("execution_mumu_mapping_unbound");
            return callback(mapping);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_running) throw new IOException("execution_mumu_discovery_running");
            _disposed = true;
            for (var index = _held.Count - 1; index >= 0; index--) _held[index].Dispose();
            _resources.Dispose();
        }
    }
}
