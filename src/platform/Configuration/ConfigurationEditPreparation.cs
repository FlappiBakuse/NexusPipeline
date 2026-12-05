using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

internal sealed class ConfigurationEditPreparation(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts, AdapterEditHook? adapter)
{
    internal PreparedConfigurationEdit Prepare(Guid sessionId, ConfigurationEditRequest request,
        Func<ConfigurationTarget, FileTreeSnapshot, FileTreeSnapshot>? initialize)
    {
        if (sessionId == Guid.Empty) throw new ConfigurationException("configuration_edit_session_invalid");
        request = ConfigurationEditPolicy.Freeze(request);
        ValidateTargets(instance, request);
        var plans = new List<PreparedConfigurationPlan>();
        var revisions = new ConfigurationRevisionStore(instance, database, contracts);
        var blobs = new RuntimePayloadStore(instance, contracts);
        var archive = new RuntimeTreeTransfer(new(SnapshotBudget.Default), blobs);
        try
        {
            foreach (var target in request.Targets)
            {
                var targetPath = ConfigurationTargetPaths.Canonical(target.TargetPath);
                var saved = request.DraftBinding is null ? revisions.Read(target.Address) : null;
                if ((saved?.Revision ?? 0) != target.ExpectedRevision) throw new ConfigurationException("configuration_revision_conflict");
                if (saved is not null)
                {
                    ConfigurationRevisionPolicy.RequireCurrentContract(saved, target.Contract);
                    revisions.FreezeProfileContent(saved, default);
                }
                var before = archive.Capture(targetPath, default);
                var tree = initialize is null ? saved?.Tree ?? before.Snapshot : initialize(target, before.Snapshot);
                if (target.WritePolicy?.Adapter is { } rule)
                    tree = (adapter ?? throw new ConfigurationException("configuration_edit_adapter_unavailable"))
                        .Apply(sessionId, target.Address, target.ExpectedRevision, tree, rule, "editPrepare");
                var candidate = new ArchivedFileTree(tree, [], Array.AsReadOnly(tree.Entries.Where(entry => entry.Kind == FileObjectKind.File)
                    .Select(entry => new BlobReference($"blobs/content/{entry.Sha256}.bin", entry.SizeBytes, entry.Sha256!)).Distinct().ToArray()));
                var plan = new FrozenConfigurationExchange(instance.InstanceId, sessionId, Guid.NewGuid(), JournalKind.ConfigEdit,
                    targetPath, PhysicalObjectIdentity.Read(Path.GetDirectoryName(targetPath)!), before, candidate)
                    { EditPolicy = target.WritePolicy, Editor = request.Editor,
                        PhysicalClaims = request.Editor is null ? [] : PhysicalResourceAdmission.Read(target.TargetPath, global::NexusPipeline.Core.Maintenance.ResourceClaimMode.Mutation, true) };
                plans.Add(new ConfigurationPlanCodec(instance, blobs).Freeze(plan));
            }
            return new(instance, sessionId, request, plans);
        }
        catch { for (var index = plans.Count - 1; index >= 0; index--) plans[index].Dispose(); throw; }
    }

    internal static void ValidateTargets(RuntimeInstance instance, ConfigurationEditRequest request)
        => ConfigurationTargetPaths.Validate(instance, request.Targets);
}
