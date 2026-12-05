using NexusPipeline.Platform.Maintenance;
using System.Security.Cryptography;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Automation;

public sealed record AssetReceiptEvidence(AssetPreparationReceipt Receipt, string Sha256);

public sealed class AssetEvidenceSnapshot : IDisposable
{
    private List<IDisposable>? _held;
    public IReadOnlyDictionary<string, AssetReceiptEvidence> Receipts { get; }

    internal AssetEvidenceSnapshot(Dictionary<string, AssetReceiptEvidence> receipts, List<IDisposable> held)
        { Receipts = new System.Collections.ObjectModel.ReadOnlyDictionary<string, AssetReceiptEvidence>(receipts); _held = held; }

    public void Dispose()
    {
        var held = Interlocked.Exchange(ref _held, null);
        if (held is null) return;
        for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose();
    }
}

public sealed class AssetEvidenceStore(RuntimeInstance instance, NexusStateDatabase database)
{
    private readonly AssetEvidenceCodec _codec = new(instance);

    public AssetPreparationWorkspace CreateWorkspace(FrozenAssetPreparation frozen, string planDigest)
    {
        var plan = frozen.ReadWire();
        VerifyDigest(frozen, planDigest);
        RequireExecuting(plan, planDigest);
        var path = PathFor(AssetEvidenceCodec.WorkspacePath(plan));
        using var parent = new PhysicalDirectoryLease(Path.GetDirectoryName(path)!, AssetEvidenceCodec.Physical(plan.WorkspaceParentIdentity));
        ExclusiveDirectory.Create(path);
        return _codec.Workspace(plan, JournalWriterRegistration.CurrentWriter.WriterId, PhysicalObjectIdentity.Read(path));
    }

    public AssetReceiptEvidence Write(FrozenAssetPreparation frozen, string planDigest, AssetPreparationWorkspace workspace,
        AssetPreparationReceipt receipt)
    {
        var plan = frozen.ReadWire();
        VerifyDigest(frozen, planDigest);
        RequireExecuting(plan, planDigest);
        var expected = _codec.DecodeWorkspace(BoundedJson.Serialize(workspace, null), plan);
        if (expected.WriterId != JournalWriterRegistration.CurrentWriter.WriterId.ToString("D") || receipt.WriterId != expected.WriterId)
            throw new IOException("asset_receipt_writer_unbound");
        var asset = plan.Assets.FirstOrDefault(value => AssetPreparationAcceptance.Step(value.Content.Sha256) == receipt.StepId)
            ?? throw new IOException("asset_receipt_step_unbound");
        var bytes = BoundedJson.Serialize(receipt, null);
        var verified = _codec.DecodeReceipt(bytes, plan, planDigest, asset);
        return WriteVerified(plan, planDigest, expected, asset, verified, bytes);
    }

    internal AssetReceiptEvidence WritePrepared(AssetPreparationPlan plan, string planDigest, AssetPreparationWorkspace workspace,
        AssetPreparationDefsAsset asset, PhysicalObjectIdentity? identity)
    {
        RequireExecuting(plan, planDigest);
        var writer = JournalWriterRegistration.CurrentWriter.WriterId;
        if (workspace.WriterId != writer.ToString("D")) throw new IOException("asset_receipt_writer_unbound");
        var (receipt, bytes) = _codec.EncodeReceipt(plan, planDigest, asset, writer, identity);
        return WriteVerified(plan, planDigest, workspace, asset, receipt, bytes);
    }

    private AssetReceiptEvidence WriteVerified(AssetPreparationPlan plan, string planDigest, AssetPreparationWorkspace workspace,
        AssetPreparationDefsAsset asset, AssetPreparationReceipt receipt, byte[] bytes)
    {
        var path = PathFor(workspace.RelativePath);
        using var parent = new PhysicalDirectoryLease(Path.GetDirectoryName(path)!, AssetEvidenceCodec.Physical(workspace.ParentIdentity));
        using var directory = new PhysicalDirectoryLease(path, AssetEvidenceCodec.Physical(workspace.Identity));
        database.Write((connection, transaction) =>
        {
            var journal = Guid.Parse(plan.JournalId);
            if (receipt.Stage == "completed")
            {
                using var started = DatabaseConnections.Command(connection, transaction,
                    "SELECT receipt_json FROM asset_preparation_receipts WHERE journal_id=$0 AND name=$1;",
                    journal.ToString("D"), FileName(asset, "started"));
                var verified = _codec.DecodeReceipt(
                    started.ExecuteScalar() as byte[] ?? throw new IOException("asset_started_receipt_unbound"), plan, planDigest, asset);
                if (verified.Stage != "started" || verified.WriterId != receipt.WriterId)
                    throw new IOException("asset_started_receipt_unbound");
            }
            DatabaseConnections.Execute(connection, transaction,
                "INSERT INTO asset_preparation_receipts VALUES($0,$1,$2);",
                journal, FileName(asset, receipt.Stage), bytes);
            return true;
        }, durable: receipt.Stage == "started");
        return new(receipt, Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    public AssetEvidenceSnapshot Read(FrozenAssetPreparation frozen, string planDigest, AssetPreparationWorkspace workspace)
    {
        var plan = frozen.ReadWire();
        VerifyDigest(frozen, planDigest);
        var expected = _codec.DecodeWorkspace(BoundedJson.Serialize(workspace, null), plan);
        if (!new JournalWriterStore(database).IsRegistered(Guid.Parse(plan.JournalId), Guid.Parse(expected.WriterId)))
            throw new IOException("asset_workspace_writer_unregistered");
        var path = PathFor(expected.RelativePath);
        var held = new List<IDisposable>();
        try
        {
            held.Add(new PhysicalDirectoryLease(Path.GetDirectoryName(path)!, AssetEvidenceCodec.Physical(expected.ParentIdentity)));
            held.Add(new PhysicalDirectoryLease(path, AssetEvidenceCodec.Physical(expected.Identity)));
            var allowed = plan.Assets.Where(value => !value.WasPresent).DistinctBy(value => value.Content.Sha256)
                .SelectMany(asset => new[] { (Name: FileName(asset, "started"), Asset: asset, Stage: "started"),
                    (Name: FileName(asset, "completed"), Asset: asset, Stage: "completed") }).ToDictionary(value => value.Name, StringComparer.Ordinal);
            if (Directory.EnumerateFileSystemEntries(path).Any())
                throw new IOException("asset_evidence_entry_unknown");
            using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
            using var command = DatabaseConnections.Command(connection, null,
                "SELECT name,receipt_json FROM asset_preparation_receipts WHERE journal_id=$0 ORDER BY name LIMIT 513;", plan.JournalId);
            using var entries = command.ExecuteReader();
            var receipts = new Dictionary<string, AssetReceiptEvidence>(StringComparer.Ordinal);
            while (entries.Read())
            {
                if (receipts.Count == 512) throw new IOException("asset_evidence_inventory_limit");
                var name = entries.GetString(0);
                if (!allowed.TryGetValue(name, out var item)) throw new IOException("asset_evidence_entry_unknown");
                var bytes = (byte[])entries.GetValue(1);
                var receipt = _codec.DecodeReceipt(bytes, plan, planDigest, item.Asset);
                if (receipt.Stage != item.Stage || receipt.WriterId != expected.WriterId) throw new IOException("asset_evidence_scope_unbound");
                receipts.Add(name, new(receipt, Convert.ToHexStringLower(SHA256.HashData(bytes))));
            }
            foreach (var asset in plan.Assets.Where(value => !value.WasPresent))
                if (receipts.ContainsKey(FileName(asset, "completed")) && !receipts.ContainsKey(FileName(asset, "started")))
                    throw new IOException("asset_completed_without_started_receipt");
            return new(receipts, held);
        }
        catch { for (var index = held.Count - 1; index >= 0; index--) held[index].Dispose(); throw; }
    }

    internal static string FileName(AssetPreparationDefsAsset asset, string stage) => asset.Content.Sha256 + "." + stage + ".json";

    private static void VerifyDigest(FrozenAssetPreparation frozen, string digest)
    {
        if (frozen.Digest != digest) throw new IOException("asset_evidence_plan_digest_unbound");
    }

    private void RequireExecuting(AssetPreparationPlan plan, string planDigest)
    {
        if (plan.InstanceId != instance.InstanceId.ToString("D") || database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot)
            throw new IOException("asset_evidence_instance_unbound");
        var id = Guid.Parse(plan.JournalId);
        var registered = new OperationRecoveryStore(database).ReadJournal(id);
        var gate = new NexusPipeline.Platform.Storage.Sqlite.JournalEffectGate(database).Read(id);
        if (registered.OperationId.ToString("D") != plan.OperationId || registered.PlanDigest != planDigest ||
            registered.Kind.ToString() != "AssetPrepare" || registered.Phase != JournalPhase.Applying ||
            !registered.ResourceKeys.SequenceEqual(plan.ResourceKeys) || gate.State != EffectGateState.Entered ||
            !new JournalWriterStore(database).IsRegistered(id, JournalWriterRegistration.CurrentWriter.WriterId))
            throw new IOException("asset_evidence_execution_unbound");
    }

    private string PathFor(string relative) => PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(instance.RuntimeRoot, relative));
}
