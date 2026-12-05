using System.Text.Json;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Automation;

internal sealed class AssetEvidenceCodec(RuntimeInstance instance)
{
    internal AssetPreparationWorkspace Workspace(AssetPreparationPlan plan, Guid writerId, PhysicalObjectIdentity identity) =>
        DecodeWorkspace(BoundedJson.Serialize(new AssetPreparationWorkspace
        {
            Format = "nexus.asset.preparation.workspace", Version = 1, InstanceId = plan.InstanceId,
            OperationId = plan.OperationId, JournalId = plan.JournalId, WriterId = writerId.ToString("D"),
            RelativePath = WorkspacePath(plan), Identity = Wire(identity), ParentIdentity = plan.WorkspaceParentIdentity
        }, null), plan);

    internal AssetPreparationWorkspace DecodeWorkspace(ReadOnlyMemory<byte> bytes, AssetPreparationPlan plan)
    {
        var value = StrictJson.ReadFrozen<AssetPreparationWorkspace>(bytes);
        if (value.Format != "nexus.asset.preparation.workspace" || value.Version != 1 || value.InstanceId != instance.InstanceId.ToString("D") || value.InstanceId != plan.InstanceId ||
            value.OperationId != plan.OperationId || value.JournalId != plan.JournalId ||
            value.RelativePath != WorkspacePath(plan) || value.ParentIdentity != plan.WorkspaceParentIdentity ||
            value.Identity.VolumeSerial != value.ParentIdentity.VolumeSerial || value.Identity == value.ParentIdentity ||
            !CanonicalId(value.WriterId)) throw new IOException("asset_workspace_identity_unbound");
        return value;
    }

    internal (AssetPreparationReceipt Receipt, byte[] Bytes) EncodeReceipt(AssetPreparationPlan plan, string planDigest,
        AssetPreparationDefsAsset asset, Guid writerId, PhysicalObjectIdentity? identity)
    {
        var bytes = BoundedJson.Serialize(new AssetPreparationReceipt
        {
            Format = "nexus.asset.preparation.receipt", Version = 1, InstanceId = plan.InstanceId,
            OperationId = plan.OperationId, JournalId = plan.JournalId, WriterId = writerId.ToString("D"),
            PlanDigest = planDigest, StepId = AssetPreparationAcceptance.Step(asset.Content.Sha256),
            Stage = identity is null ? "started" : "completed", Content = asset.Content,
            ParentIdentity = asset.ParentIdentity, Identity = identity is null ? null : Wire(identity)
        }, null);
        return (DecodeReceipt(bytes, plan, planDigest, asset), bytes);
    }

    internal AssetPreparationReceipt DecodeReceipt(ReadOnlyMemory<byte> bytes, AssetPreparationPlan plan, string planDigest,
        AssetPreparationDefsAsset asset)
    {
        var value = StrictJson.ReadFrozen<AssetPreparationReceipt>(bytes);
        if (value.Format != "nexus.asset.preparation.receipt" || value.Version != 1 || value.Stage is not ("started" or "completed") ||
            value.InstanceId != instance.InstanceId.ToString("D") || value.InstanceId != plan.InstanceId ||
            value.OperationId != plan.OperationId || value.JournalId != plan.JournalId || value.PlanDigest != planDigest ||
            value.StepId != AssetPreparationAcceptance.Step(asset.Content.Sha256) || value.Content != asset.Content ||
            value.ParentIdentity != asset.ParentIdentity || asset.WasPresent || !CanonicalId(value.WriterId) ||
            (value.Stage == "completed") != (value.Identity is not null) ||
            value.Identity is { } identity && (identity.VolumeSerial != value.ParentIdentity.VolumeSerial || identity == value.ParentIdentity))
            throw new IOException("asset_receipt_identity_unbound");
        return value;
    }

    internal static string WorkspacePath(AssetPreparationPlan plan) => "temp/asset-preparations/" + plan.JournalId;
    internal static PhysicalObjectIdentity Physical(ExecutionValuesPhysicalIdentity value) => new(value.VolumeSerial, value.FileId);
    private static ExecutionValuesPhysicalIdentity Wire(PhysicalObjectIdentity value) => new() { VolumeSerial = value.VolumeSerial, FileId = value.FileId };
    private static bool CanonicalId(string value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty && id.ToString("D") == value;
}
