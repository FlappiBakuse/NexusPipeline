using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Emulation;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed record MuMuDiscoveryMapping(string Endpoint, long Index, BlobReference InfoEvidence, string ManagerImageSha256);
internal sealed record MuMuEndpointMapping(Guid InstanceId, string Endpoint, long Index, string ManagerImageSha256);

[SupportedOSPlatform("windows")]
internal sealed class PreparedMuMuDiscovery : IDisposable
{
    private readonly object _gate = new();
    private readonly RuntimeInstance _instance;
    private readonly InstanceLease _lease;
    private readonly RuntimePayloadStore _blobs;
    private readonly ResourceOperationLease _resources;
    private readonly List<IDisposable> _held = [];
    private readonly ExecutionValuesInterpreterImage _manager;
    private readonly string _endpoint;
    private MuMuDiscoveryMapping? _mapping;
    private bool _started, _running, _disposed;

    private PreparedMuMuDiscovery(RuntimeInstance instance, InstanceLease lease, ContractReader contracts,
        ResourceOperationLease resources, ExecutionValuesInterpreterImage manager, string endpoint)
    {
        _instance = instance; _lease = lease; _blobs = new(instance, contracts);
        _resources = resources; _manager = manager; _endpoint = endpoint;
    }

    internal static PreparedMuMuDiscovery Prepare(RuntimeInstance instance, ContractReader contracts, InstanceLease lease,
        ResourceLeaseManager resources, string managerPath, string endpoint)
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
        var discovery = new PreparedMuMuDiscovery(instance, lease, contracts, admission, manager, normalized);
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
            var mapping = new MuMuEndpointMapping(_instance.InstanceId, _endpoint, index, _manager.Sha256);
            var reference = _blobs.PersistPlan(BoundedJson.Serialize(mapping, RuntimeDocumentFile.Json));
            _held.Add(_blobs.OpenVerified(reference));
            _mapping = new(_endpoint, index, reference, _manager.Sha256);
        }
        finally
        {
            try { _resources.Dispose(); }
            finally { lock (_gate) _running = false; }
        }
    }

    private async Task<string> ReadManagerOutputAsync(TimeSpan timeout, CancellationToken cancellation)
    {
        using var job = new OwnedWorkerJob(kernelIdentityOnly: true);
        using var output = new OwnedProcessOutput();
        var raw = new TargetCommandOutput(null);
        var capture = new ProcessOutputCapture(output, raw, 128, 4096);
        var lines = DiscardLinesAsync(capture);
        int? exit;
        ProcessOutputDrain drain;
        try
        {
            var root = job.Start(_manager.Path, ExecutionAndroidCommands.MuMuInfo, Path.GetDirectoryName(_manager.Path)!,
                _instance.InstanceId, _resources.OperationId, _ => { }, output);
            exit = await job.AwaitRootAsync(root, timeout, cancellation).ConfigureAwait(false);
        }
        finally
        {
            output.CloseUnstartedEnds();
            if (!await job.StopAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false)) throw new IOException("execution_mumu_stop_unconfirmed");
            drain = await capture.DrainAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            await lines.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        }
        cancellation.ThrowIfCancellationRequested();
        if (exit != 0) throw new IOException("execution_mumu_info_failed");
        if (!raw.IsComplete || drain.DeadlineExceeded) throw new IOException("execution_mumu_output_incomplete");
        return new UTF8Encoding(false, true).GetString(raw.Read(ProcessOutputSource.StandardOutput));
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

    private static async Task DiscardLinesAsync(ProcessOutputCapture capture)
    { await foreach (var _ in capture.Lines.ReadAllAsync().ConfigureAwait(false)) { } }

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
