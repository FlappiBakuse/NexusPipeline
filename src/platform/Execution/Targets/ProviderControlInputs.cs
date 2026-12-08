using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Extensibility.Execution;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal static class ProviderControlInputs
{
    internal static ExecutionProviderBootstrap Build(ExecutionPlanStep step, ExecutionProviderSession identity, long attemptOrdinal) => new()
    {
        Format = "nexus.execution.provider-bootstrap", Version = 1, AttemptOrdinal = attemptOrdinal,
        Purpose = step.Purpose,
        IdempotencyKey = RetryAuthorityPolicy.BindingKey(identity.RunId, step.StepId), Identity = WireIdentity(identity),
        PipeName = "NexusExecutionProvider-" + identity.Nonce, Upstream = (step.Provider ?? throw Invalid()).Upstream,
        UpstreamArguments = step.Provider.UpstreamArguments.ToArray(), WorkingDirectory = step.WorkingDirectory,
        ConfigurationTargets = step.ConfigurationTargets.ToArray(), MaximumEvents = ProviderProtocolState.MaximumEvents,
        Device = step.Purpose == "initialization" || step.Provider.TargetControl != true ? null : new() {
            Kind = step.Target?.Kind ?? throw Invalid(), PipeName = "NexusExecutionDevice-" + identity.Nonce },
        Project = step.Adapter?.Compiled is not { } compiled ? null : new()
        { Fingerprint = compiled.Sha256, PipeName = "NexusExecutionProject-" + identity.Nonce }
    };

    internal static void RequireFits(ExecutionPlanStep step)
    {
        if (step.Provider is null) return;
        var placeholder = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
        var identity = new ExecutionProviderSession(placeholder, placeholder, placeholder, placeholder, placeholder,
            step.StepId, step.Provider.ExtensionId, step.Provider.EntryId, placeholder, new string('f', 64), new string('f', 64));
        _ = ExecutionProviderFrames.Encode(Build(step, identity, 99), ExecutionProviderFrames.MaximumBootstrapBytes);
    }

    internal static long Ordinal(NexusPipeline.Platform.Storage.RuntimeInstance instance,
        NexusPipeline.Platform.Storage.Sqlite.NexusStateDatabase database, NexusPipeline.Platform.Serialization.ContractReader contracts,
        StepEvidenceBinding binding)
    {
        var parent = new NexusPipeline.Platform.Storage.Sqlite.OperationRecoveryStore(database).ReadJournal(binding.ParentJournalId);
        var attempt = AttemptPreparedBinding.ReadPlan(instance, contracts, parent, null);
        if (attempt.AttemptId != binding.AttemptId.ToString("D") || attempt.RunId != binding.RunId.ToString("D") ||
            attempt.OperationId != binding.ParentOperationId.ToString("D")) throw Invalid();
        return attempt.AttemptOrdinal;
    }

    internal static ExecutionProviderSession Identity(StepEvidenceBinding binding, ExecutionPlanStep step, string nonce) =>
        new(binding.InstanceId, binding.ParentOperationId, binding.ParentJournalId, binding.RunId, binding.AttemptId,
            binding.StepId, (step.Provider ?? throw Invalid()).ExtensionId, step.Provider.EntryId,
            Guid.Parse(step.Provider.ActivationId), binding.PlanDigest, nonce);

    internal static ExecutionProviderEventIdentity WireIdentity(ExecutionProviderSession value) => new()
    {
        InstanceId = value.InstanceId.ToString("D"), ParentOperationId = value.ParentOperationId.ToString("D"),
        ParentJournalId = value.ParentJournalId.ToString("D"), RunId = value.RunId.ToString("D"),
        AttemptId = value.AttemptId.ToString("D"), StepId = value.StepId, ExtensionId = value.ExtensionId,
        EntryId = value.EntryId, ActivationId = value.ActivationId.ToString("D"), PlanDigest = value.PlanDigest, Nonce = value.Nonce
    };

    internal static ExecutionProviderSignal ReadSignal(ReadOnlyMemory<byte> bytes)
    {
        using var document = StrictJson.Parse(bytes);
        var root = document.RootElement;
        var value = StrictJson.ReadFrozen<ExecutionProviderEvent>(root);
        var identity = value.Identity;
        if (value.Format != "nexus.execution.provider-event" || value.Version != 1 || value.Sequence is < 1 or > 10002 ||
            !ControlRequestJson.IsUuid(identity.InstanceId) || !ControlRequestJson.IsUuid(identity.ParentOperationId) ||
            !ControlRequestJson.IsUuid(identity.ParentJournalId) || !ControlRequestJson.IsUuid(identity.RunId) ||
            !ControlRequestJson.IsUuid(identity.AttemptId) || !ControlRequestJson.IsUuid(identity.ActivationId) ||
            !ControlRequestJson.ExtensionId(identity.ExtensionId) || !ControlRequestJson.Text(identity.StepId, 1, 120) ||
            identity.EntryId is not { Length: >= 1 and <= 120 } entry || entry[0] is < 'a' or > 'z' ||
            entry.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '-')) ||
            !ControlRequestJson.Digest(identity.PlanDigest) || !ControlRequestJson.Digest(identity.Nonce) ||
            root.EnumerateObject().Any(property => property.Value.ValueKind == JsonValueKind.Null) || !ValidEvent(value))
            throw ControlRequestJson.Invalid();
        return Signal(value);
    }

    private static bool ValidEvent(ExecutionProviderEvent value) => value.Kind switch
    {
        "started" => value.Outcome is null && value.ReasonCode is null && value.Message is null,
        "progress" => value.Outcome is null && value.ReasonCode is null && ControlRequestJson.Text(value.Message, 0, 256),
        "terminal" => value.Message is null && value.Outcome is ("succeeded" or "failed" or "cancelled") &&
            value.ReasonCode is { Length: >= 1 and <= 80 } reason && reason[0] is >= 'a' and <= 'z' &&
            reason.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_'),
        _ => false
    };

    private static ExecutionProviderSignal Signal(ExecutionProviderEvent value) => new(new(
        Guid.Parse(value.Identity.InstanceId), Guid.Parse(value.Identity.ParentOperationId), Guid.Parse(value.Identity.ParentJournalId),
        Guid.Parse(value.Identity.RunId), Guid.Parse(value.Identity.AttemptId), value.Identity.StepId, value.Identity.ExtensionId,
        value.Identity.EntryId, Guid.Parse(value.Identity.ActivationId), value.Identity.PlanDigest, value.Identity.Nonce),
        value.Sequence, Enum.Parse<ProviderEventKind>(value.Kind, true), value.Outcome is null ? null :
            Enum.Parse<EngineOutcome>(value.Outcome, true), value.ReasonCode);

    private static IOException Invalid() => new("execution_provider_bootstrap_unbound");
}

internal sealed class ProviderWorkspace : IDisposable
{
    private readonly List<StableDirectoryLease> _held = [];
    internal ExecutionWorkspace Grant { get; }

    internal ProviderWorkspace(RuntimeInstance instance, InstanceLease lease, ExecutionProviderSession identity)
    {
        lease.VerifyHeld(instance);
        var path = Location(instance, identity);
        if (Path.Combine(path, "outputs").Length >= 248) throw new IOException("execution_workspace_path_budget");
        var parent = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(PhysicalPathPolicy.NormalizeWithoutLinks(parent));
        using var ancestor = StableDirectoryLease.Acquire(parent);
        ExclusiveDirectory.Create(path);
        try
        {
            _held.Add(StableDirectoryLease.Acquire(path));
            var input = Path.Combine(path, "inputs"); var output = Path.Combine(path, "outputs");
            ExclusiveDirectory.Create(input); _held.Add(StableDirectoryLease.Acquire(input));
            ExclusiveDirectory.Create(output); _held.Add(StableDirectoryLease.Acquire(output));
            Grant = new() { Path = path, Identity = Identity(path), InputIdentity = Identity(input), OutputIdentity = Identity(output) };
        }
        catch { Dispose(); throw; }
    }

    private static ExecutionValuesPhysicalIdentity Identity(string path)
    {
        var value = PhysicalObjectIdentity.Read(path);
        return new() { VolumeSerial = value.VolumeSerial, FileId = value.FileId };
    }
    private static string Location(RuntimeInstance instance, ExecutionProviderSession identity) =>
        Path.Combine(instance.RuntimeRoot, "work", identity.Nonce[..32]);
    private static IOException Invalid() => new("execution_workspace_unbound");
    public void Dispose() { for (var index = _held.Count - 1; index >= 0; index--) _held[index].Dispose(); _held.Clear(); }
}
