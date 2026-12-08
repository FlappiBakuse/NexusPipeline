using System.Collections.Immutable;
using System.Threading.Channels;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Serialization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Globalization;
using System.Runtime.Versioning;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Execution;

[SupportedOSPlatform("windows")]
internal sealed class HookOutputCapture : IDisposable
{
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly ContractReader _contracts;
    private readonly InstanceLease _lease;
    private readonly StepEvidenceBinding _binding;
    private readonly string _role;
    private readonly ConfigurationWriterProcess? _writer;
    private readonly ScriptConfigRunSession? _controller;
    private readonly OwnedProcessOutput _output = new();
    private readonly ProcessOutputCapture _capture;
    private readonly RawOutputRecorder _raw;
    private readonly Task _lines;
    private bool _started;

    internal HookOutputCapture(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, InstanceLease lease,
        StepEvidenceBinding binding, string role, ConfigurationWriterProcess? writer, ScriptConfigRunSession? controller,
        BindingRawAllowance? bindingAllowance, AttemptWriterState? preparedState)
    {
        if (!ExecutionBindingRoles.IsHook(role) || (writer is null) == (controller is null)) throw new IOException("execution_hook_capture_unbound");
        _instance = instance; _database = database; _contracts = contracts; _lease = lease;
        _binding = binding; _role = role; _writer = writer; _controller = controller;
        var reader = new StepEvidenceReader(instance, database, contracts);
        var context = preparedState is null ? reader.Context(binding, role) : reader.ContextFromValidatedRead(binding,
            preparedState.Journal, preparedState.Attempt, preparedState.Total, preparedState.Latest, role);
        var path = RunFileLocation.ArtifactStem(instance, database, contracts, binding, context.Total) + "_" + role + ".log";
        var limit = bindingAllowance is null ? BindingOutputBudget.Remaining(instance, database, contracts, binding) : RawOutputCodec.MaximumRecordedBytes;
        _raw = new(instance, path, binding, readsFiles: false, decodeLines: false, limit, bindingAllowance,
            lease.LiveLogs.Register(binding, role), null, captureJudgementLog: false);
        _capture = new(_output, _raw, 128, 4096);
        _lines = DrainLinesAsync();
    }

    internal void Start()
    {
        if (_started) throw new IOException("execution_hook_start_closed");
        _started = true;
        try { if (_writer is not null) _writer.Start(_output); else _controller!.Start(_output); }
        catch { _output.CloseUnstartedEnds(); throw; }
    }

    private async Task DrainLinesAsync()
    { await foreach (var _ in _capture.Lines.ReadAllAsync().ConfigureAwait(false)) { } }

    internal void ObserveRootExit()
    {
        if (_writer is not null) _writer.UseStepEvidence(_binding, null, (_, _) => true);
        else _controller!.UseStepEvidence(_binding, null, (_, _) => true);
    }

    internal async Task<PreparedHookResult> CollectAsync(StoppedConfigurationEditor stopped, TimeSpan timeout)
    {
        if (!_started) _output.CloseUnstartedEnds();
        if ((await _capture.DrainAsync(timeout).ConfigureAwait(false)).DeadlineExceeded)
            throw new IOException("execution_hook_output_collection_pending");
        await _lines.ConfigureAwait(false);
        var raw = await _raw.Completion.WaitAsync(timeout).ConfigureAwait(false);
        return _writer is not null
            ? PreparedHookResult.Live(_instance, _database, _contracts, _lease, _binding, _role, raw, _writer, stopped)
            : PreparedHookResult.Live(_instance, _database, _contracts, _lease, _binding, _role, raw, _controller!, stopped);
    }

    public void Dispose()
    {
        _raw.Dispose(); _output.Dispose();
    }
}
