using System.Text.Json;
using System.Security.Cryptography;
using NexusPipeline.Extensibility;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

public sealed class ExecutionPlanCodec(RuntimeInstance instance, ContractReader contracts, RuntimePayloadStore blobs)
{
    public FrozenExecutionPlan Inspect(ExecutionPlan wire, ReadOnlyMemory<byte> definitionBytes) => Inspect(wire, definitionBytes, null, null);

    internal FrozenExecutionPlan Inspect(ExecutionPlan wire, ReadOnlyMemory<byte> definitionBytes,
        IReadOnlyDictionary<string, byte[]>? providerManifests, PlanInputLease? inputs)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(wire);
        var definitions = definitionBytes.ToArray();
        var held = new List<IDisposable>();
        try
        {
            var plan = Decode(bytes, held, definitions, providerManifests, true);
            var snapshot = plan.ReadWire();
            if (inputs is null) PlanInputLease.Acquire(snapshot, held);
            else inputs.Require(snapshot);
            ExecutionPlanResources.RequireCurrent(snapshot);
            return plan;
        }
        finally { Release(held); }
    }

    public PreparedExecutionPlan Freeze(ExecutionPlan wire) => Freeze(wire, new PlanInputLease());

    internal PreparedExecutionPlan Freeze(ExecutionPlan wire, PlanInputLease inputs)
    {
        var held = new List<IDisposable> { inputs };
        try
        {
            var plan = Decode(JsonSerializer.SerializeToUtf8Bytes(wire), held, null, null, true);
            var snapshot = plan.ReadWire();
            inputs.Require(snapshot);
            ExecutionPlanResources.RequireCurrent(snapshot);
            var reference = blobs.PersistPlan(plan.Export());
            held.Add(blobs.OpenVerified(reference));
            return new(plan, reference, held, inputs);
        }
        catch { Release(held); throw; }
    }

    public FrozenExecutionPlan Read(BlobReference reference)
    {
        var held = new List<IDisposable>();
        try { return ReadHeld(reference, held); }
        finally { Release(held); }
    }

    internal FrozenExecutionPlan ReadHeld(BlobReference reference, List<IDisposable> held)
    {
        if (reference.RelativePath != $"blobs/plans/{reference.Sha256}.json") throw new IOException("execution_plan_reference_invalid");
        return Decode(ReadBlob(reference, held), held, null, null, true);
    }

    internal ExecutionPlan ReadMetadataHeld(BlobReference reference, List<IDisposable> held)
    {
        if (reference.RelativePath != $"blobs/plans/{reference.Sha256}.json") throw new IOException("execution_plan_reference_invalid");
        return Decode(ReadBlob(reference, held), held, verifyMappingContent: false, definitionBytes: null, providerManifests: null).ReadWire();
    }

    private FrozenExecutionPlan Decode(byte[] bytes, List<IDisposable> held, byte[]? definitionBytes,
        IReadOnlyDictionary<string, byte[]>? providerManifests, bool verifyMappingContent)
    {
        var plan = ReadFrozen(bytes);
        ExecutionPlanSources.RequireCanonicalId(plan.RunId);
        if (plan.QueueId is not null) ExecutionPlanSources.RequireCanonicalId(plan.QueueId);
        if (plan.InstanceId != instance.InstanceId.ToString("D") || blobs.Instance.InstanceId != instance.InstanceId ||
            Guid.Parse(plan.RunId) == Guid.Empty) throw new IOException("execution_plan_identity_invalid");
        foreach (var root in plan.RootBindings)
            if (Within(root.Path, instance.RuntimeRoot) || Within(instance.RuntimeRoot, root.Path)) throw new IOException("execution_root_overlaps_runtime");
        var content = plan.DefinitionBundle;
        if (content.RelativePath != $"blobs/content/{content.Sha256}.bin") throw new IOException("execution_definition_reference_invalid");
        var definition = definitionBytes ?? ReadBlob(new(content.RelativePath, content.SizeBytes, content.Sha256), held);
        if (definitionBytes is not null &&
            (definition.LongLength != content.SizeBytes || Convert.ToHexStringLower(SHA256.HashData(definition)) != content.Sha256))
            throw new IOException("execution_definition_reference_invalid");
        var bundle = ReadDefinitions(definition);
        ExecutionPlanGraph.Validate(plan);
        JudgementNetworkBinding.Validate(plan);
        ExecutionPlanSources.Validate(plan, bundle);
        foreach (var mapping in ExecutionTargetInputs.MappingReferences(plan, blobs, verifyContent: verifyMappingContent))
            if (verifyMappingContent || mapping.RelativePath.StartsWith("blobs/plans/", StringComparison.Ordinal))
                held.Add(blobs.OpenVerified(mapping));
        ValidateExtensions(plan);
        NexusPipeline.Platform.Emulation.EmulatorPlanBinding.Require(plan, blobs, contracts, held);
        foreach (var reference in ExecutionAdapterBinding.Require(plan, bundle, blobs, contracts, held, providerManifests, verifyMappingContent))
            if (providerManifests is null || !providerManifests.ContainsKey(reference.Sha256)) held.Add(blobs.OpenVerified(reference));
        ExecutionProviderBinding.Require(plan, blobs, contracts, held, providerManifests);
        if (!plan.ResourceKeys.SequenceEqual(ExecutionPlanResources.Derive(plan))) throw new IOException("execution_resource_scope_unbound");
        return new(bytes);
    }

    internal static ExecutionPlan ReadFrozen(ReadOnlyMemory<byte> bytes)
    {
        var plan = StrictJson.ReadFrozen<ExecutionPlan>(bytes);
        if (plan.Format != "nexus.execution.plan" || plan.Version != 1 || plan.SettingsRevision is < 0 or > 9007199254740991 ||
            plan.Selection.Count is < 1 or > 4096 || plan.ConfigurationSlots.Count > 4096 || plan.SourceRevisions.Count is < 1 or > 4096 ||
            plan.RootBindings.Count is < 1 or > 128 || plan.Steps.Count is < 1 or > 4096 || plan.PhysicalClaims.Count is < 1 or > 4096 ||
            plan.ResourceKeys.Count is < 1 or > 4096 || plan.ExtensionLocks.Count > 256 ||
            plan.CompletionAction is not ("none" or "shutdown" or "hibernate" or "restart" or "exitHost"))
            throw new JsonException("unsupported_or_invalid_contract");
        return plan;
    }

    internal static AutomationBundle ReadDefinitions(ReadOnlyMemory<byte> bytes)
    {
        var bundle = StrictJson.ReadFrozen<AutomationBundle>(bytes);
        if (bundle.Format != "nexus.automation.bundle" || bundle.Version != 1 || bundle.Roots.Count > 128 ||
            bundle.Scripts.Count > 4096 || bundle.Users.Count > 4096 || bundle.Bindings.Count > 4096 ||
            bundle.Queues.Count > 4096 || bundle.Schedules.Count > 4096 || bundle.Attachments.Count > 256)
            throw new JsonException("unsupported_or_invalid_contract");
        return bundle;
    }

    private byte[] ReadBlob(BlobReference reference, List<IDisposable> held)
    {
        if (reference.SizeBytes is < 1 or > StrictJson.MaximumBytes) throw new IOException("execution_input_size_invalid");
        var input = blobs.OpenVerified(reference);
        held.Add(input);
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        return bytes;
    }

    private static void ValidateExtensions(ExecutionPlan plan)
    {
        var locks = plan.ExtensionLocks.ToDictionary(item => item.ExtensionId, StringComparer.Ordinal);
        var required = plan.Steps.Where(step => step.EngineKind == "extensionWorker" || step.Adapter is not null).Select(step => step.ExtensionId!)
            .Concat(plan.Steps.Select(step => step.Adapter?.CompiledProvider).OfType<string>())
            .Concat(plan.Steps.Select(step => step.Target?.Android?.Emulator?.ExtensionId).OfType<string>())
            .Concat(plan.Steps.Select(step => step.Provider?.ExtensionId).OfType<string>()).ToHashSet(StringComparer.Ordinal);
        if (!required.SetEquals(locks.Keys) || locks.Values.Any(item => item.ContractFingerprint != SdkIdentity.ContractFingerprint))
            throw new IOException("execution_extension_lock_unbound");
    }

    private static void Release(List<IDisposable> held)
    {
        for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose();
    }

    private static bool Within(string parent, string child)
    {
        var relative = Path.GetRelativePath(parent, child);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }
}
