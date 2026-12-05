using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using System.Collections.Immutable;
using System.Text.Json;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;

namespace NexusPipeline.Platform.Configuration;

public sealed record FrozenConfigurationExchange(Guid InstanceId, Guid OperationId, Guid JournalId, JournalKind Kind,
    string TargetPath, PhysicalObjectIdentity ParentIdentity, ArchivedFileTree Before, ArchivedFileTree Candidate)
{
    public EditWritePolicy? EditPolicy { get; init; }
    public ConfigurationEditorCommand? Editor { get; init; }
    public BlobReference? RunState { get; init; }
    public ImmutableArray<ResourceClaim> PhysicalClaims { get; init; } = [];
}

public sealed class ConfigurationPlanCodec(RuntimeInstance instance, RuntimePayloadStore blobs)
{
    public PreparedConfigurationPlan Freeze(FrozenConfigurationExchange plan)
    {
        Validate(plan, null);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(ToWire(plan));
        var frozen = Decode(bytes, null, out var state);
        VerifyContents(frozen, state);
        var held = new List<Stream>();
        try
        {
            foreach (var reference in References(frozen, state).OrderBy(item => item.Sha256, StringComparer.Ordinal))
                held.Add(blobs.OpenVerified(reference));
            var referenceToPlan = blobs.PersistPlan(bytes);
            held.Add(blobs.OpenVerified(referenceToPlan));
            return new(frozen, referenceToPlan, held);
        }
        catch
        {
            foreach (var input in held) input.Dispose();
            throw;
        }
    }

    public FrozenConfigurationExchange Read(BlobReference reference)
    {
        var plan = ReadStructure(reference, out var state);
        VerifyContents(plan, state);
        return plan;
    }

    internal FrozenConfigurationExchange ReadStructure(BlobReference reference) => ReadStructure(reference, out _);

    internal FrozenConfigurationExchange ReadStructure(BlobReference reference, out FrozenRunState? state)
    {
        using var input = OpenPlan(reference);
        return DecodeStream(input, null, out state);
    }

    internal OpenedPlan OpenStructure(BlobReference reference) => new(this, reference);

    internal sealed class OpenedPlan : IDisposable
    {
        private readonly ConfigurationPlanCodec _owner;
        private readonly BlobReference _reference;
        private readonly List<IDisposable> _held = [];
        internal FrozenConfigurationExchange Plan { get; }
        internal FrozenRunState? State { get; }

        internal OpenedPlan(ConfigurationPlanCodec owner, BlobReference reference)
        {
            _owner = owner; _reference = reference;
            try
            {
                var input = owner.OpenPlan(reference);
                _held.Add(input);
                Plan = owner.DecodeStream(input, _held, out var state);
                State = state;
            }
            catch { Dispose(); throw; }
        }

        internal void RequireReference(RuntimeInstance runtime, JournalDocument physical)
        {
            ObjectDisposedException.ThrowIf(_held.Count == 0, this);
            if (_owner.Instance != runtime || Plan.JournalId != physical.JournalId || _reference.RelativePath != physical.PlanPath ||
                _reference.Sha256 != physical.PlanDigest) throw new IOException("configuration_journal_plan_unbound");
        }

        internal FrozenConfigurationExchange ReadContents(RuntimeInstance runtime, JournalDocument physical)
        {
            ReadStructure(runtime, physical);
            _owner.VerifyContents(Plan, State);
            return Plan;
        }

        internal FrozenConfigurationExchange ReadStructure(RuntimeInstance runtime, JournalDocument physical)
        {
            RequireReference(runtime, physical);
            return Plan;
        }

        public void Dispose()
        {
            for (var index = _held.Count - 1; index >= 0; index--) _held[index].Dispose();
            _held.Clear();
        }
    }

    private RuntimeInstance Instance => instance;

    private Stream OpenPlan(BlobReference reference)
    {
        if (reference.SizeBytes is < 1 or > StrictJson.MaximumBytes || reference.RelativePath != $"blobs/plans/{reference.Sha256}.json")
            throw new IOException("configuration_plan_reference_invalid");
        return blobs.OpenVerified(reference);
    }

    internal FrozenConfigurationExchange ReadHeld(BlobReference reference, List<IDisposable> held, bool metadataOnly,
        out FrozenRunState? state)
    {
        var input = OpenPlan(reference);
        held.Add(input);
        var plan = DecodeStream(input, held, out state);
        if (metadataOnly) return plan;
        PhysicalPathPolicy.NormalizeWithoutLinks(plan.TargetPath);
        var references = plan.Before.Contents.Concat(plan.Candidate.Contents);
        if (state is not null) references = references.Concat(RunStateCodec.Contents(state));
        foreach (var content in references.Distinct()) held.Add(blobs.OpenVerified(content));
        if (state is not null)
            new ConfigurationTaskTransformation(blobs).ValidateSelected(state.ConfigurationOperationId, state.Source, state.Tasks, plan.Candidate.Snapshot, inputTree: state.InputTree, cancellationToken: default);
        return plan;
    }

    private FrozenConfigurationExchange DecodeStream(Stream input, List<IDisposable>? held, out FrozenRunState? state)
    {
        var bytes = new byte[checked((int)input.Length)];
        input.ReadExactly(bytes);
        return Decode(bytes, held, out state);
    }

    private FrozenConfigurationExchange Decode(ReadOnlyMemory<byte> bytes, List<IDisposable>? held, out FrozenRunState? state)
    {
        var wire = StrictJson.ReadFrozen<ConfigurationExchangePlan>(bytes);
        if (wire.Format != "nexus.configuration.exchange-plan" || wire.Version != 1 ||
            wire.OperationKind is not ("configExchange" or "configEdit")) throw new IOException("configuration_plan_identity_invalid");
        var identities = Array.AsReadOnly(wire.OriginalObjects.Select(item => new PhysicalTreeObject(item.RelativePath, FileTreeProtocol.FromWire(item.Identity))).ToArray());
        var plan = new FrozenConfigurationExchange(Guid.Parse(wire.InstanceId), Guid.Parse(wire.OperationId), Guid.Parse(wire.JournalId),
            Enum.Parse<JournalKind>(wire.OperationKind, true), wire.TargetPath, FileTreeProtocol.FromWire(wire.ParentIdentity),
            FileTreeProtocol.FromWire(wire.Before, identities), FileTreeProtocol.FromWire(wire.Candidate, []))
            { RunState = wire.RunState is null ? null : new(wire.RunState.RelativePath, wire.RunState.SizeBytes, wire.RunState.Sha256),
                Editor = wire.Editor is null ? null : EditorCommandPolicy.Freeze(new(wire.Editor.ExecutablePath, wire.Editor.ExecutableSha256,
                    wire.Editor.Arguments.ToImmutableArray(), wire.Editor.WorkingDirectory) { ExclusiveProgram = wire.Editor.ExclusiveProgram == true,
                    ExclusiveProgramInUserSession = wire.Editor.ExclusiveProgramInUserSession == true }, true),
                PhysicalClaims = wire.PhysicalClaims?.Select(item => new ResourceClaim(item.ResourceKey, Enum.Parse<ResourceClaimMode>(item.Mode, true))).ToImmutableArray() ?? [],
                EditPolicy = wire.EditPolicy is null ? null : EditWriteRules.Freeze(new(
                wire.EditPolicy.WritableRoots.ToImmutableArray(), wire.EditPolicy.ResultShapes.Select(value => Enum.Parse<FileObjectKind>(value, true)).ToImmutableArray())
                { Adapter = wire.EditPolicy.Adapter is null ? null : new(wire.EditPolicy.Adapter.ExtensionId,
                    wire.EditPolicy.Adapter.ManifestSha256, wire.EditPolicy.Adapter.ScriptSha256, wire.EditPolicy.Adapter.ResourceId,
                    wire.EditPolicy.Adapter.RelativePath, wire.EditPolicy.Adapter.Field, wire.EditPolicy.Adapter.PrepareValue, wire.EditPolicy.Adapter.CommitValue),
                  Documents = wire.EditPolicy.Documents?.Select(rule => new EditDocumentRule(rule.RelativePath,
                    Enum.Parse<ConfigurationSyntax>(rule.Syntax, true), rule.Required)).ToImmutableArray() ?? [] }) };
        state = plan.RunState is null ? null : held is null
            ? new RunStateCodec(instance, blobs).ReadStructure(plan.RunState)
            : new RunStateCodec(instance, blobs).ReadHeld(plan.RunState, held);
        Validate(plan, state);
        return plan;
    }

    private void Validate(FrozenConfigurationExchange plan, FrozenRunState? state)
    {
        if (plan.InstanceId != instance.InstanceId || plan.OperationId == Guid.Empty || plan.JournalId == Guid.Empty ||
            plan.Kind is not (JournalKind.ConfigExchange or JournalKind.ConfigEdit))
            throw new IOException("configuration_plan_identity_invalid");
        var target = PhysicalPathPolicy.NormalizeSyntax(plan.TargetPath);
        var root = Path.GetPathRoot(target)!;
        if (target == root || target != plan.TargetPath || IsWithin(instance.RuntimeRoot, target) || IsWithin(target, instance.RuntimeRoot))
            throw new IOException("configuration_plan_target_invalid");
        RuntimeTreeTransfer.ValidateArchive(plan.Before);
        RuntimeTreeTransfer.ValidateArchive(plan.Candidate);
        if (plan.RunState is not null)
        {
            state ??= new RunStateCodec(instance, blobs).ReadStructure(plan.RunState);
            if (plan.Kind != JournalKind.ConfigExchange || state.ConfigurationOperationId != plan.OperationId)
                throw new IOException("configuration_run_state_plan_unbound");
        }
        if (plan.EditPolicy is not null)
        {
            if (plan.Kind != JournalKind.ConfigEdit && plan.RunState is null) throw new IOException("configuration_editor_policy_kind_invalid");
            EditWriteRules.Freeze(plan.EditPolicy);
        }
        if (plan.Editor is not null)
        {
            EditorCommandPolicy.Freeze(plan.Editor, true);
            if (plan.Kind != JournalKind.ConfigEdit || plan.EditPolicy is null || plan.PhysicalClaims.IsDefaultOrEmpty ||
                PhysicalPathPolicy.NormalizeSyntax(plan.Editor.ExecutablePath) != plan.Editor.ExecutablePath ||
                PhysicalPathPolicy.NormalizeSyntax(plan.Editor.WorkingDirectory) != plan.Editor.WorkingDirectory)
                throw new IOException("configuration_editor_command_unbound");
        }
        if (plan.PhysicalClaims.IsDefault || plan.PhysicalClaims.Length > 4096 ||
            plan.PhysicalClaims.Any(claim => claim is null || !Enum.IsDefined(claim.Mode) || claim.ResourceKey.Length > 512 ||
                !claim.ResourceKey.StartsWith("filesystem:", StringComparison.Ordinal) || claim.ResourceKey.Any(char.IsControl)) ||
            plan.PhysicalClaims.Select(item => item.ResourceKey).Distinct(StringComparer.Ordinal).Count() != plan.PhysicalClaims.Length ||
            !plan.PhysicalClaims.SequenceEqual(plan.PhysicalClaims.OrderBy(item => item.ResourceKey, StringComparer.Ordinal)) ||
            plan.PhysicalClaims.Length != 0 && plan.Editor is null && plan.RunState is null)
            throw new IOException("configuration_physical_claims_invalid");
        var identities = plan.Before.OriginalObjects;
        var paths = plan.Before.Snapshot.Entries.Select(entry => entry.RelativePath).ToHashSet(StringComparer.Ordinal);
        if (identities.Count != plan.Before.Snapshot.Entries.Count ||
            identities.Select(item => item.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != identities.Count ||
            identities.Any(item => item.Identity.VolumeSerial != plan.ParentIdentity.VolumeSerial ||
                !paths.Contains(item.RelativePath)))
            throw new IOException("configuration_plan_original_identity_incomplete");
    }

    private static bool IsWithin(string parent, string child)
    {
        var relative = Path.GetRelativePath(parent, child);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative);
    }

    private void VerifyContents(FrozenConfigurationExchange plan, FrozenRunState? state)
    {
        PhysicalPathPolicy.NormalizeWithoutLinks(plan.TargetPath);
        var contents = plan.Before.Contents.Concat(plan.Candidate.Contents);
        if (state is not null) contents = contents.Concat(RunStateCodec.Contents(state));
        foreach (var blob in contents.Distinct()) blobs.Verify(blob);
        if (state is null) return;
        new ConfigurationTaskTransformation(blobs).ValidateSelected(state.ConfigurationOperationId, state.Source, state.Tasks, plan.Candidate.Snapshot, inputTree: state.InputTree, cancellationToken: default);
    }

    internal IReadOnlyList<BlobReference> References(FrozenConfigurationExchange plan)
        => References(plan, plan.RunState is { } reference ? new RunStateCodec(instance, blobs).ReadStructure(reference) : null);

    private static IReadOnlyList<BlobReference> References(FrozenConfigurationExchange plan, FrozenRunState? state)
    {
        var references = plan.Before.Contents.Concat(plan.Candidate.Contents);
        if (plan.RunState is { } reference)
        {
            if (state is null || plan.Kind != JournalKind.ConfigExchange || state.ConfigurationOperationId != plan.OperationId)
                throw new IOException("configuration_run_state_plan_unbound");
            references = references.Concat(RunStateCodec.References(state)).Append(reference);
        }
        return references.Distinct().ToArray();
    }

    private static ConfigurationExchangePlan ToWire(FrozenConfigurationExchange plan) => new()
    {
        Format = "nexus.configuration.exchange-plan", Version = 1,
        InstanceId = plan.InstanceId.ToString("D"), OperationId = plan.OperationId.ToString("D"), JournalId = plan.JournalId.ToString("D"),
        OperationKind = plan.Kind == JournalKind.ConfigExchange ? "configExchange" : "configEdit", TargetPath = plan.TargetPath,
        RunState = plan.RunState is null ? null : new() { RelativePath = plan.RunState.RelativePath, SizeBytes = plan.RunState.SizeBytes, Sha256 = plan.RunState.Sha256 },
        ParentIdentity = FileTreeProtocol.ToWire(plan.ParentIdentity), Before = FileTreeProtocol.ToWire(plan.Before.Snapshot), Candidate = FileTreeProtocol.ToWire(plan.Candidate.Snapshot),
        Editor = plan.Editor is null ? null : new() { ExclusiveProgram = plan.Editor.ExclusiveProgram ? true : null,
            ExclusiveProgramInUserSession = plan.Editor.ExclusiveProgramInUserSession ? true : null, ExecutablePath = plan.Editor.ExecutablePath, ExecutableSha256 = plan.Editor.ExecutableSha256,
            Arguments = plan.Editor.Arguments, WorkingDirectory = plan.Editor.WorkingDirectory },
        PhysicalClaims = plan.PhysicalClaims.IsDefaultOrEmpty ? null : plan.PhysicalClaims.Select(item => new ConfigurationExchangePlanPhysicalClaimsItem
            { ResourceKey = item.ResourceKey, Mode = item.Mode.ToString().ToLowerInvariant() }).ToArray(),
        EditPolicy = plan.EditPolicy is null ? null : new() { WritableRoots = plan.EditPolicy.WritableRoots,
            Adapter = plan.EditPolicy.Adapter is null ? null : new() { ExtensionId = plan.EditPolicy.Adapter.ExtensionId,
                ManifestSha256 = plan.EditPolicy.Adapter.ManifestSha256, ScriptSha256 = plan.EditPolicy.Adapter.ScriptSha256,
                ResourceId = plan.EditPolicy.Adapter.ResourceId, RelativePath = plan.EditPolicy.Adapter.RelativePath,
                Field = plan.EditPolicy.Adapter.Field, PrepareValue = plan.EditPolicy.Adapter.PrepareValue, CommitValue = plan.EditPolicy.Adapter.CommitValue },
            Documents = plan.EditPolicy.Documents.IsEmpty ? null : plan.EditPolicy.Documents.Select(rule => new ConfigurationExchangePlanEditPolicyDocumentsItem
                { RelativePath = rule.RelativePath, Syntax = WireSyntax(rule.Syntax), Required = rule.Required }).ToArray(),
            ResultShapes = plan.EditPolicy.ResultShapes.Select(shape => shape.ToString().ToLowerInvariant()).ToArray() },
        OriginalObjects = plan.Before.OriginalObjects.Select(item => new ConfigurationExchangePlanOriginalObjectsItem
            { RelativePath = item.RelativePath, Identity = FileTreeProtocol.ToWire(item.Identity) }).ToArray()
    };

    private static string WireSyntax(ConfigurationSyntax syntax)
    {
        var text = syntax.ToString();
        return char.ToLowerInvariant(text[0]) + text[1..];
    }

}

public sealed class PreparedConfigurationPlan : IDisposable
{
    private List<Stream>? _held;
    private readonly FrozenConfigurationExchange _plan;
    private readonly BlobReference _reference;

    internal PreparedConfigurationPlan(FrozenConfigurationExchange plan, BlobReference reference, List<Stream> held)
    {
        _plan = plan;
        _reference = reference;
        _held = held;
    }

    public FrozenConfigurationExchange Plan
    {
        get { ObjectDisposedException.ThrowIf(Volatile.Read(ref _held) is null, this); return _plan; }
    }

    public BlobReference Reference
    {
        get { ObjectDisposedException.ThrowIf(Volatile.Read(ref _held) is null, this); return _reference; }
    }

    public void Dispose()
    {
        var held = Interlocked.Exchange(ref _held, null);
        if (held is null) return;
        for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose();
    }
}

internal static class ConfigurationOperationState
{
    internal static JournalDocument Read(this OperationStateStore states, Guid id, ConfigurationPlanCodec.OpenedPlan? plan)
    {
        var current = states.Read(id);
        plan?.RequireReference(states.Instance, current);
        return current;
    }
}
