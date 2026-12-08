using NexusPipeline.Core.Configuration;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using System.Text.Json;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

public sealed class ConfigurationWorkspaceCodec
{
    public JsonElement Encode(PreparedConfigurationExchange prepared, string planDigest)
    {
        var wire = new ConfigurationWorkspace
        {
            Format = "nexus.configuration.workspace", Version = 1,
            InstanceId = prepared.Plan.InstanceId.ToString("D"), JournalId = prepared.Plan.JournalId.ToString("D"),
            PlanDigest = planDigest, WorkPath = prepared.WorkPath,
            WorkIdentity = ToWire(prepared.WorkIdentity),
            CandidateObjects = prepared.CandidateObjects.Select(item => new ConfigurationWorkspaceCandidateObjectsItem
                { RelativePath = item.RelativePath, Identity = ToWire(item.Identity) }).ToArray()
        };
        Bind(wire, prepared.Plan, planDigest, requireLivePath: true);
        return JsonSerializer.SerializeToElement(wire);
    }

    public PreparedConfigurationExchange Decode(JsonElement identity, FrozenConfigurationExchange plan, string expectedPlanDigest)
        => Decode(identity, plan, expectedPlanDigest, requireLivePath: true);

    internal PreparedConfigurationExchange Decode(JsonElement identity, FrozenConfigurationExchange plan, string expectedPlanDigest, bool requireLivePath)
    {
        var wire = StrictJson.ReadFrozen<ConfigurationWorkspace>(identity);
        return Bind(wire, plan, expectedPlanDigest, requireLivePath);
    }

    private static PreparedConfigurationExchange Bind(ConfigurationWorkspace wire, FrozenConfigurationExchange plan,
        string expectedPlanDigest, bool requireLivePath)
    {
        var expectedPath = Path.Combine(Path.GetDirectoryName(plan.TargetPath)!, ".nexus-" + plan.JournalId.ToString("D"));
        if (wire.Format != "nexus.configuration.workspace" || wire.Version != 1 ||
            wire.InstanceId != plan.InstanceId.ToString("D") || wire.JournalId != plan.JournalId.ToString("D") ||
            wire.PlanDigest != expectedPlanDigest || wire.WorkPath != expectedPath ||
            wire.WorkIdentity.VolumeSerial != plan.ParentIdentity.VolumeSerial)
            throw new IOException("configuration_workspace_identity_unbound");
        var objects = wire.CandidateObjects.Select(item => new PhysicalTreeObject(item.RelativePath, FromWire(item.Identity))).ToArray();
        var originalIdentities = plan.Before.OriginalObjects.Select(item => item.Identity).ToHashSet();
        var candidatePaths = plan.Candidate.Snapshot.Entries.Select(item => item.RelativePath).ToHashSet(StringComparer.Ordinal);
        var workIdentity = FromWire(wire.WorkIdentity);
        if (objects.Length != plan.Candidate.Snapshot.Entries.Count || objects.Select(item => item.RelativePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() != objects.Length ||
            objects.Select(item => item.Identity).Distinct().Count() != objects.Length ||
            objects.Any(item => item.Identity == workIdentity || originalIdentities.Contains(item.Identity) ||
                item.Identity.VolumeSerial != plan.ParentIdentity.VolumeSerial || !candidatePaths.Contains(item.RelativePath)))
            throw new IOException("configuration_workspace_inventory_incomplete");
        if (requireLivePath) PhysicalPathPolicy.NormalizeWithoutLinks(wire.WorkPath);
        return new(plan, wire.WorkPath, workIdentity, Array.AsReadOnly(objects));
    }

    private static ExecutionValuesPhysicalIdentity ToWire(PhysicalObjectIdentity identity) => new()
        { VolumeSerial = identity.VolumeSerial, FileId = identity.FileId };
    private static PhysicalObjectIdentity FromWire(ExecutionValuesPhysicalIdentity identity) => new(identity.VolumeSerial, identity.FileId);
}
