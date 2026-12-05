using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Maintenance;

internal sealed record MaintenanceCommitIntent(string Format, int Version, long BeforeRevision, BlobReference Receipt)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BlobReference? Installation { get; init; }
}
internal sealed record MaintenanceCommitEntry(MaintenanceCommitIntent Intent, Guid HandoffId,
    Guid StartupGeneration, ProcessIdentity Host, string JobName, PhysicalObjectIdentity InstalledRoot);

[SupportedOSPlatform("windows")]
internal sealed class MaintenanceCommitCodec(RuntimeInstance instance, ContractReader contracts)
{
    internal const string Format = "nexus.maintenance.startup-commit";
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    internal MaintenanceCommitEntry? ReadHistory(IReadOnlyList<JournalDocument> history,
        FrozenPayloadApply plan, BlobReference planReference, HostUpdateSource source,
        IReadOnlyList<MaintenancePhysicalEntry> physical)
    {
        MaintenanceCommitEntry? result = null;
        foreach (var document in history)
        {
            var participants = document.Root.GetProperty("participants").EnumerateArray().Where(IsParticipant).ToArray();
            if (participants.Length == 0)
            {
                if (result is not null) throw Invalid();
                continue;
            }
            if (result is not null || participants.Length != 1 || document.Phase != JournalPhase.Committed ||
                physical.Count != MaintenancePhysicalCodec.Sequence(plan).Length ||
                document.Revision != physical[^1].Intent.BeforeRevision + 2) throw Invalid();
            var participant = participants[0];
            var identity = participant.GetProperty("identity");
            var intent = StrictJson.DecodeExact<MaintenanceCommitIntent>(identity, Options) ?? throw Invalid();
            if (intent.Format != Format || intent.Version != 1 || intent.BeforeRevision != document.Revision - 1 ||
                participant.GetProperty("kind").GetString() != "process" ||
                participant.GetProperty("resourceKey").GetString() != "maintenance:host-payload" ||
                intent.Receipt.SizeBytes is < 1 or > StrictJson.MaximumBytes ||
                intent.Receipt.RelativePath != "blobs/plans/" + intent.Receipt.Sha256 + ".json") throw Invalid();
            result = ReadReceipt(intent, plan, planReference, source, physical[^1].Record);
            var receipts = document.Root.GetProperty("receipts");
            if (receipts.GetArrayLength() != 1 || receipts[0].GetProperty("stepId").GetString() != "maintenance-startup" ||
                receipts[0].GetProperty("effect").GetString() != "completed" ||
                receipts[0].GetProperty("detailCode").GetString() != "candidate_started") throw Invalid();
        }
        return result;
    }

    private MaintenanceCommitEntry ReadReceipt(MaintenanceCommitIntent intent, FrozenPayloadApply plan,
        BlobReference planReference, HostUpdateSource source, MaintenancePhysicalRecord installed)
    {
        using var input = new RuntimePayloadStore(instance, contracts).OpenVerified(intent.Receipt);
        var bytes = new byte[checked((int)input.Length)]; input.ReadExactly(bytes);
        var receipt = StrictJson.ReadFrozen<UpdateReceipt>(bytes);
        if (receipt is not { Format: "nexus.update.receipt", Version: 1, Stage: "candidate-prepared" } ||
            receipt.DetailCode != "candidate_startup_prepared" || receipt.Process is null || receipt.Startup is null ||
            receipt.InstanceId != instance.InstanceId.ToString("D") ||
            receipt.OperationId != plan.OperationId.ToString("D") || receipt.JournalId != plan.JournalId.ToString("D") ||
            receipt.PlanSha256 != planReference.Sha256 || receipt.PayloadManifestSha256 != source.PayloadManifest.Sha256 ||
            receipt.OldPayloadSha256 != StartupReceiptStore.TreeDigest(plan.Before.Snapshot) ||
            receipt.CandidatePayloadSha256 != StartupReceiptStore.TreeDigest(plan.Candidate.Snapshot)) throw Invalid();
        var release = new UpdateSourceCodec(instance, contracts).RequireFrozenBinding(source, plan);
        var store = receipt.StoreBinding; var binding = release.StoreBinding;
        if (store.Channel != (binding.Channel == Core.Extensions.ExtensionStoreChannel.Stable ? "stable" : "develop") ||
            store.GenerationId != binding.GenerationId.ToString("D") || store.Sequence != binding.Sequence ||
            store.CatalogUrl != binding.CatalogUrl || store.CatalogSha256 != binding.CatalogSha256 ||
            store.SignatureUrl != binding.SignatureUrl) throw Invalid();
        using var manifestInput = new RuntimePayloadStore(instance, contracts).OpenVerified(source.PayloadManifest);
        var manifestBytes = new byte[checked((int)manifestInput.Length)]; manifestInput.ReadExactly(manifestBytes);
        var manifest = new UpdateManifestCodec(contracts).Read(manifestBytes, release, requiredProfile: null, archiveFiles: null);
        var host = receipt.Process;
        var process = new ProcessIdentity(checked((int)host.ProcessId), DateTime.FromFileTimeUtc(host.CreatedFileTime),
            host.ImagePath, host.ImageSha256, host.UserSid, host.IsElevated);
        var expected = manifest.Files.Single(file => file.RelativePath == manifest.HostEntry);
        if (!StringComparer.OrdinalIgnoreCase.Equals(process.ImagePath, PhysicalPathPolicy.NormalizeSyntax(Path.Combine(plan.TargetPath, manifest.HostEntry))) ||
            process.ImageSha256 != expected.Sha256) throw Invalid();
        var startup = receipt.Startup; var installedRoot = startup.InstalledRoot;
        var identity = new PhysicalObjectIdentity(installedRoot.VolumeSerial, installedRoot.FileId);
        var handoff = Guid.ParseExact(startup.HandoffId, "D");
        var generation = Guid.ParseExact(startup.GenerationId, "D");
        var job = startup.JobName;
        if (handoff == Guid.Empty || generation == Guid.Empty || receipt.CorrelationId != handoff.ToString("D") ||
            job.Length != 50 || !job.StartsWith("Local\\NexusWorker-", StringComparison.Ordinal) ||
            !Guid.TryParseExact(job[18..], "N", out _) ||
            ApplicationTree.Installed(plan, installed.CandidateObjects).OriginalIdentity != identity)
            throw Invalid();
        var result = new MaintenanceCommitEntry(intent, handoff, generation, process, job, identity);
        new MaintenanceInstallation(instance, contracts).RequireCommit(source, plan, profile: null, result);
        return result;
    }

    internal static bool IsParticipant(JsonElement participant) =>
        participant.TryGetProperty("identity", out var identity) && identity.TryGetProperty("format", out var format) &&
        format.ValueKind == JsonValueKind.String && format.GetString() == Format;

    internal static JsonObject Participant(MaintenanceCommitIntent intent) => new()
    {
        ["participantId"] = Guid.NewGuid().ToString("D"), ["kind"] = "process", ["resourceKey"] = "maintenance:host-payload",
        ["identity"] = JsonSerializer.SerializeToNode(intent, Options)
    };
    private static IOException Invalid() => new("maintenance_startup_commit_unbound");
}
