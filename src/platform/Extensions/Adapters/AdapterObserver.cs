using NexusPipeline.Platform.Composition;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage.Recovery;
using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
internal sealed class AdapterObserver
{
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly InstanceLease _lease;
    private readonly ResourceLeaseManager _resources;
    private readonly ContractReader _contracts;
    private readonly PayloadApplyRoots _roots;
    private readonly ExtensionActivator _activator;
    private readonly SecretAccessPolicy _secrets;

    internal AdapterObserver(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ResourceLeaseManager resources, ContractReader contracts, PayloadApplyRoots roots,
        ExtensionActivator activator, SecretAccessPolicy secrets)
    {
        lease.VerifyHeld(instance); lease.RequireExtensionActivator(activator, resources);
        secrets.RequireOwner(instance, database, lease, resources);
        _instance = instance; _database = database; _lease = lease; _resources = resources;
        _contracts = contracts; _roots = roots; _activator = activator; _secrets = secrets;
    }

    private ImmutableArray<AdapterTaskObservation> Observe(AttemptInvocation current)
    {
        current.Check();
        if (!current.Output.IsComplete) return Unavailable("adapter_output_incomplete");
        try
        {
            var response = Replay(current.Blobs, current.Output, (events, final, checkpoint) =>
            {
                current.Events = events;
                current.LogComplete = final;
                current.Checkpoint = checkpoint;
                return Execute(current, "observe", default).GetAwaiter().GetResult();
            });
            var observed = (response.Observations ?? []).ToDictionary(item => item.TaskId, StringComparer.Ordinal);
            if (observed.Values.Any(item => string.IsNullOrWhiteSpace(item.ReasonCode) || item.ReasonCode.Any(char.IsControl)))
                return Unavailable("adapter_observation_unavailable");
            var result = current.Step.Tasks.Where(task => task.IsSelected).Select(task => observed.TryGetValue(task.TaskId, out var value)
                ? TaskAdapterProtocol.ReadObservation(value)
                : new AdapterTaskObservation(task.TaskId, AdapterObservationState.Unknown, "adapter_task_unobserved", default)).ToImmutableArray();
            _ = AdapterSelectionPolicy.Freeze(new FrozenAdapterRetry(current.Identity, current.RetryKey, result));
            return result;
        }
        catch (Exception error) when (IsAdapterFailure(error))
        {
            return Unavailable("adapter_observation_unavailable");
        }

        ImmutableArray<AdapterTaskObservation> Unavailable(string reason)
        {
            current.ObservationUnavailable = true;
            return Unknown(current, reason);
        }
    }

    internal static TaskAdapter Replay(RuntimePayloadStore blobs, RawOutputManifest output,
        Func<IReadOnlyList<TaskLogEvent>, bool, string?, TaskAdapter> observe)
    {
        TaskAdapter? last = null;
        var complete = AdapterLogReader.Read(blobs, output, (events, final) =>
        {
            last = observe(events, final, last?.ObservationCheckpoint);
            if (!final && last.ObservationCheckpoint is null) throw new JsonException("adapter_observation_checkpoint_required");
        });
        if (!complete || last is null) throw new JsonException("adapter_output_incomplete");
        return last;
    }

    private async ValueTask<ImmutableArray<string>> SelectRetryAsync(AttemptInvocation current)
    {
        current.Check();
        if (current.ObservationUnavailable)
        {
            current.RetryFailure = new IOException("adapter_retry_unavailable");
            return [];
        }
        try
        {
            var retry = AdapterSelectionPolicy.Freeze(new FrozenAdapterRetry(current.Identity, current.RetryKey, current.Observed));
            var response = await Execute(current, "retry", default).ConfigureAwait(false);
            var selected = response.SelectedTaskIds!.ToImmutableArray();
            AdapterTaskPolicy.RequireOriginalResults(current.Step.Tasks.Select(TaskAdapterProtocol.ReadTask).ToImmutableArray(),
                retry.Observations, selected);
            return selected;
        }
        catch (Exception error) when (error is ArgumentException || IsAdapterFailure(error))
        {
            current.Check();
            current.RetryFailure = error;
            return [];
        }
    }

    internal async ValueTask<(BlobReference Reference, ImmutableArray<AdapterTaskObservation> Observations)?> ObserveOwnedAsync(AcceptedExecutionAdmission accepted, StepEvidenceBinding binding,
        RawOutputReference rawOutput, Action requireActualStep)
    {
        accepted.Prepared.RequireLive(); _lease.VerifyHeld(_instance);
        var total = accepted.Prepared.Total.Plan.ReadWire();
        var attempt = accepted.Prepared.Attempt.Plan.ReadWire();
        var step = total.Steps.Single(item => item.StepId == binding.StepId);
        if (step.Adapter is null) return null;
        if (accepted.Root.OperationId != accepted.Identity.OperationId || binding.ParentOperationId != accepted.Identity.OperationId ||
            binding.ParentJournalId != accepted.Receipt.JournalId || binding.InstanceId != _instance.InstanceId || binding.PlanDigest != accepted.Receipt.Plan.Sha256 ||
            binding.RunId.ToString("D") != total.RunId || binding.AttemptId.ToString("D") != attempt.AttemptId)
            throw new UnauthorizedAccessException("adapter_attempt_owner_unbound");
        using var held = accepted.Root.Borrow(_resources, accepted.Identity.OperationId, ExecutionPlanResources.Claims(total));
        var context = new StepEvidenceReader(_instance, _database, _contracts).Context(binding, "process");
        if (context.Job.JobName != binding.JobName || context.Job.WriterId != binding.WriterId || context.Job.SessionId != binding.SessionId)
            throw new UnauthorizedAccessException("adapter_step_writer_unbound");
        var blobs = new RuntimePayloadStore(_instance, _contracts);
        var resources = ReadOriginalResources(accepted.Identity.OperationId, total, attempt, step, blobs);
        var compiled = step.Adapter.Compiled is { } compilation ? CompiledProjectSnapshot.Read(_instance, blobs,
            new(compilation.RelativePath, compilation.SizeBytes, compilation.Sha256), verifyContents: false) : null;
        var identity = new FrozenAdapterAttempt(accepted.Identity.OperationId, binding.RunId, binding.AttemptId, binding.StepId, binding.PlanDigest);
        void Live()
        {
            accepted.Prepared.RequireLive(); held.VerifyHeld();
            if (!accepted.Root.IsActive) throw new UnauthorizedAccessException("adapter_attempt_expired");
        }
        var bindingId = Guid.Parse(step.BindingId!);
        var scriptId = Guid.Parse(step.ScriptId!);
        var bindingRevision = total.SourceRevisions.Single(item => item.EntityKind == "binding" && item.EntityId == step.BindingId).Revision;
        var scriptRevision = total.SourceRevisions.Single(item => item.EntityKind == "script" && item.EntityId == step.ScriptId).Revision;
        void CheckOwner()
        {
            Live(); requireActualStep();
            RequireInstallation(step);
        }
        void CheckCatalog(AutomationCatalog definitions)
        {
            var bindingNow = definitions.Bindings.SingleOrDefault(item => item.Id == bindingId);
            var scriptNow = definitions.Scripts.SingleOrDefault(item => item.Id == scriptId);
            if (bindingNow is null || scriptNow is null || bindingNow.ScriptId != scriptNow.Id || bindingNow.UserId.ToString("D") != step.UserId ||
                bindingNow.Revision != bindingRevision || scriptNow.Revision != scriptRevision || scriptNow.ExtensionId != step.ExtensionId)
                throw new IOException("adapter_current_binding_changed");
        }
        ExecutionTaskRetry? retry;
        using (var history = _database.AttemptReads?.Find(binding.ParentJournalId) is null
            ? null : AttemptPlanReadScope.HoldAttempt(_instance, _contracts, _database, binding.ParentJournalId))
        {
            retry = TaskRetryEvidence.ForJob(_instance, _contracts, total, binding);
        }
        using var invocation = new AttemptInvocation(identity, step, accepted.Root, resources, blobs, RawOutputCodec.Read(blobs, binding, rawOutput),
            context.Root?.ProcessId, total.RetryPolicy.IdempotencyKey, CheckOwner, Live, CheckCatalog, _database, compiled);
        invocation.SelectedIds = TaskRetryEvidence.InvocationIds(step, retry);
        invocation.RepetitionOffsets = TaskRetryEvidence.RepetitionOffsets(blobs, step, retry);
        var current = Observe(invocation);
        var observations = current;
        if (retry is not null)
        {
            var original = AdapterObservationCodec.Read(blobs, retry.PreviousBinding, retry.PreviousRaw, step, retry.PreviousObservation, 0, null);
            observations = AdapterRetryPolicy.Merge(TaskRetryEvidence.Tasks(step), original.Observations, retry.Selection, current);
        }
        invocation.Observed = observations;
        var proposed = await SelectRetryAsync(invocation).ConfigureAwait(false);
        if (invocation.RetryFailure is { } failure)
            new Records.RunDiagnosticStore(_instance, _database).Record(binding.ParentJournalId, binding.StepId,
                step.UserId is { } user ? Guid.Parse(user) : null, "adapter-retry", "adapter_retry_unavailable", failure, default);
        invocation.Check();
        return (AdapterObservationCodec.Write(blobs, binding, rawOutput, step, observations, proposed, retry, retry is null ? null : current), observations);
    }

    private ValueTask<TaskAdapter> Execute(AttemptInvocation current, string phase, CancellationToken cancellationToken)
    {
        current.RequireRead();
        var runtime = _activator.RequirePublishedRuntime(current.Step.ExtensionId!);
        return runtime.InvokeAdapterAsync(current.Root, current.RequireRead, (executor, requireCurrent) =>
        {
            void CheckOwner() { current.CheckOwner(); requireCurrent(); }
            using var grant = _secrets.EnterSelectedBinding(current.Root, Guid.Parse(current.Step.BindingId!), current.Step.ExtensionId!, CheckOwner, current.CheckCatalog);
            if (executor.ManifestSha256 != current.Step.Adapter!.Manifest.Sha256 || executor.ScriptSha256 != current.Step.Adapter.Script.Sha256)
                throw new IOException("adapter_current_runtime_source_changed");
            var identity = new TaskMessageIdentity(current.Step.ExtensionId!, current.Identity.OperationId, phase,
                current.Identity.RunId, current.Identity.AttemptId, current.Identity.PlanDigest);
            using var compiled = current.Compiled is null ? null : new CompiledAdapterInput(current.Blobs, current.Compiled, current.RequireRead);
            var result = executor.Execute(current.Inputs(identity), Request(current, phase), identity, cancellationToken, compiled,
                executor.ReadsSources ? relative => AdapterSourceInputs.Read(current.Blobs, current.Step.Adapter.SourceFiles, relative, executor.AllowsSource) : null);
            current.Check(); requireCurrent();
            return ValueTask.FromResult(result);
        });
    }

    private static ImmutableArray<AdapterTaskObservation> Unknown(AttemptInvocation current, string reason) =>
        current.Step.Tasks.Where(task => task.IsSelected).Select(task => new AdapterTaskObservation(task.TaskId,
            AdapterObservationState.Unknown, reason, default)).ToImmutableArray();
    private static bool IsAdapterFailure(Exception error) => error is JsonException ||
        error is IOException { Message: "task_script_output_size_invalid" or "task_script_timeout" } ||
        error.GetType().Namespace?.StartsWith("Jint", StringComparison.Ordinal) == true;
    private static TaskAdapter Request(AttemptInvocation current, string phase)
    {
        return new TaskAdapter
            {
                Format = "nexus.task.adapter", Version = 1, Direction = "request", Phase = phase, ExtensionId = current.Step.ExtensionId!,
                OperationId = current.Identity.OperationId.ToString("D"), RunId = current.Identity.RunId.ToString("D"), AttemptId = current.Identity.AttemptId.ToString("D"),
                PlanDigest = current.Identity.PlanDigest, Compiled = current.Compiled?.Wire,
                LogEvents = phase == "observe" ? current.Events : null,
                SelectedTaskIds = phase == "observe" ? current.SelectedIds : null,
                RepetitionOffsets = phase == "observe" ? current.RepetitionOffsets : null,
                LogComplete = phase == "observe" ? current.LogComplete : null,
                ObservationCheckpoint = phase == "observe" ? current.Checkpoint : null,
                UpstreamProcessId = phase == "observe" ? current.UpstreamProcessId : null,
                Observations = phase == "retry" ? current.Observed.Select(TaskAdapterProtocol.WriteObservation).ToArray() : null,
                IdempotencyKey = phase == "retry" ? current.RetryKey : null
            };
    }

    private IReadOnlyList<TaskDefinitionsResource> ReadOriginalResources(Guid operationId, ExecutionPlan total,
        RunAttemptPlan attempt, ExecutionPlanStep step, RuntimePayloadStore blobs)
    {
        var plans = new ConfigurationPlanCodec(_instance, blobs);
        var states = new RunStateCodec(_instance, blobs);
        var definition = total.DefinitionBundle;
        using var bundleInput = blobs.OpenVerified(new(definition.RelativePath, definition.SizeBytes, definition.Sha256));
        if (bundleInput.Length > StrictJson.MaximumBytes) throw new IOException("adapter_definition_input_limit");
        var bundleBytes = new byte[checked((int)bundleInput.Length)]; bundleInput.ReadExactly(bundleBytes);
        var script = BindingSourceCodec.Resolve(ExecutionPlanCodec.ReadDefinitions(bundleBytes), step);
        var sources = attempt.ConfigurationPlans.Where(item => item.StepId == step.StepId).Select(item =>
        {
            var plan = plans.ReadStructure(AttemptPlanCodec.Reference(item.Plan));
            var state = states.Read(plan.RunState ?? throw new IOException("adapter_original_state_missing"));
            RunConfigurationBinding.Require(state, step.StepId, plan.TargetPath, attempt, total, blobs, _contracts, false, null);
            return state;
        }).ToDictionary(state => state.Source.Address.ResourceId, StringComparer.Ordinal);
        return step.Adapter!.Resources.Select(resource =>
        {
            var state = sources.GetValueOrDefault(resource.ResourceId) ?? throw new IOException("adapter_original_configuration_missing");
            var file = state.Source.Tree.Entries.Single(item => item.RelativePath == resource.RelativePath);
            if (state.Source.Revision != resource.Revision || file.Sha256 != resource.Sha256 || file.SizeBytes > 1048576) throw new IOException("adapter_original_resource_unbound");
            using var input = blobs.OpenVerified(new($"blobs/content/{file.Sha256}.bin", file.SizeBytes, file.Sha256!));
            var bytes = new byte[checked((int)input.Length)]; input.ReadExactly(bytes);
            var declaration = script.AdapterResources.Single(item => item.ResourceId == resource.ResourceId);
            var target = script.ConfigurationPaths[checked((int)declaration.DeclarationIndex)];
            return TaskResourceValue.Create(operationId, resource.ResourceId, resource.Revision,
                resource.Sha256, bytes, Enum.Parse<Core.Configuration.ConfigurationSyntax>(declaration.Syntax, true)) with { RelativePath = resource.RelativePath,
                SourcePath = target.RootId == script.RootId ? string.Join("/", new[] { target.Relative, resource.RelativePath }
                    .Where(part => part.Length != 0)) : null };
        }).ToArray();
    }

    private void RequireInstallation(ExecutionPlanStep step)
    {
        var metadata = new ExtensionInstallations(_database, _contracts, _roots).ReadRuntime(step.ExtensionId!)?.Metadata;
        if (metadata is null) throw new IOException("adapter_installed_source_missing");
        var adapter = step.Adapter!;
        if (metadata.Revision != adapter.InstalledRevision || metadata.InstallOperationId.ToString("D") != adapter.InstalledJournalId ||
            metadata.ExecutionReceipt.RelativePath != adapter.InstalledFootprint.RelativePath || metadata.ExecutionReceipt.Sha256 != adapter.InstalledFootprint.Sha256 ||
            metadata.ExecutionReceipt.SizeBytes != adapter.InstalledFootprint.SizeBytes || metadata.Package.ManifestSha256 != adapter.Manifest.Sha256)
            throw new IOException("adapter_installed_source_changed");
    }

    private sealed class AttemptInvocation(FrozenAdapterAttempt identity, ExecutionPlanStep step, ResourceOperationLease root,
        IReadOnlyList<TaskDefinitionsResource> resources, RuntimePayloadStore blobs, RawOutputManifest output,
        int? upstreamProcessId, string retryKey, Action checkOwner, Action requireLive, Action<AutomationCatalog> checkCatalog,
        NexusStateDatabase database, CompiledProjectSnapshot? compiled) : IDisposable
    {
        private int _expired;
        internal FrozenAdapterAttempt Identity => identity;
        internal ExecutionPlanStep Step => step;
        internal ResourceOperationLease Root => root;
        private TaskAdapterExecutor.AttemptInputs? _inputs;
        internal TaskAdapterExecutor.AttemptInputs Inputs(TaskMessageIdentity message) => _inputs ??= new(message, resources, step.Tasks);
        internal Action<AutomationCatalog> CheckCatalog => checkCatalog;
        internal RuntimePayloadStore Blobs => blobs;
        internal CompiledProjectSnapshot? Compiled => compiled;
        internal RawOutputManifest Output => output;
        internal int? UpstreamProcessId => upstreamProcessId;
        internal IReadOnlyList<TaskLogEvent> Events = [];
        internal IReadOnlyList<string> SelectedIds = [];
        internal IReadOnlyList<TaskDefinitionsRepetitionOffset>? RepetitionOffsets;
        internal string? Checkpoint;
        internal bool LogComplete;
        internal string RetryKey => retryKey;
        internal ImmutableArray<AdapterTaskObservation> Observed;
        internal bool ObservationUnavailable;
        internal Exception? RetryFailure;
        internal void Check()
        {
            CheckOwner();
            checkCatalog(new AutomationDefinitionStore(database).Read());
        }
        internal void CheckOwner()
        {
            if (Volatile.Read(ref _expired) != 0) throw new UnauthorizedAccessException("adapter_attempt_expired");
            checkOwner();
        }
        internal void RequireRead()
        {
            if (Volatile.Read(ref _expired) != 0 || !root.IsActive) throw new UnauthorizedAccessException("adapter_attempt_expired");
            requireLive();
        }
        public void Dispose() => Interlocked.Exchange(ref _expired, 1);
    }

}

internal static class AdapterLogReader
{
    internal static bool Read(RuntimePayloadStore blobs, RawOutputManifest raw,
        Action<IReadOnlyList<TaskLogEvent>, bool> consume)
    {
        var events = new List<TaskLogEvent>();
        var sequences = new Dictionary<int, long>();
        var files = raw.FileSources.ToDictionary(item => item.Id, item => "file:" + item.DeclarationIndex);
        var bytes = 0;
        var continuous = RawOutputReplay.Read(blobs, raw, _ => { }, observeSource: (source, line) =>
        {
            var size = line is null ? 0 : Encoding.UTF8.GetByteCount(line);
            if (events.Count == 256 || bytes + size > 65536)
            {
                consume(events.ToArray(), false); events.Clear(); bytes = 0;
            }
            // An unreadable supplemental pipe ends its original epoch without invalidating file evidence.
            var sequence = line is null ? 1 : sequences.GetValueOrDefault(source) + 1;
            sequences[source] = sequence;
            events.Add(new()
            {
                SourceId = source >= 0 ? files[source] : source == -2 ? "stdout" : "stderr",
                Epoch = line is null ? 1 : Math.Max(0, source), Sequence = sequence, Text = line ?? ""
            });
            bytes += size;
        }, includePartial: false);
        consume(events.ToArray(), continuous && raw.IsComplete);
        return continuous && raw.IsComplete;
    }
}
