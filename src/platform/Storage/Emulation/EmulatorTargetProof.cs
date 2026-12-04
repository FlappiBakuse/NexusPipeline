using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Extensibility.Emulation;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Serialization.Protocol;
using NexusPipeline.Platform.Storage.Execution;

namespace NexusPipeline.Platform.Storage.Emulation;

internal sealed record EmulatorSourceProof(string Format, int Version, EmulatorTargetSelection Selection,
    string InstallationId, string InstanceIdentity, string? ControlName, int? Index, string Directory,
    ExecutionValuesPhysicalIdentity Physical, ExecutionValuesInterpreterImage Control, ExecutionValuesInterpreterImage Adb,
    string Endpoint, ExecutionValuesPlanReference Manifest, ExecutionPlanExtensionLocksItem Lock,
    string ActivationId, long InstalledRevision, IReadOnlyList<BlobReference> Observations)
{
    public string? ProviderId { get; init; }
    public EmulatorTargetCommand? Launch { get; init; }
    public EmulatorTargetCommand? Quit { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BlueStacksAttachProcess? AttachedPlayer { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public BlueStacksAdbTransport? AdbTransport { get; init; }
}

internal static class EmulatorTargetProof
{
    internal const string Format = "nexus.emulator.source";
    internal const int Version = 1;
    private static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow };

    internal static string Vendor(string vendor) => vendor.ToLowerInvariant();

    internal static string Generation(EmulatorTarget target, PhysicalObjectIdentity physical) => EmulatorSourceLease.Hash(
        Vendor(target.Installation.Vendor) + "\n" + target.Installation.Id + "\n" + target.Instance.Identity + "\n" +
        target.Instance.Index + "\n" + target.Instance.ControlName + "\n" + EmulatorSourceLease.Identity(physical));

    internal static EmulatorTargetCommand Command(EmulatorCommand command, EmulatorTarget target)
    {
        if (command.ToolId != target.Installation.Control.Id || command.Arguments.Count is < 1 or > 8 ||
            command.Arguments.Any(value => value.Length is < 1 or > 512 || value.Any(char.IsControl))) throw Invalid();
        return new() { Arguments = command.Arguments.ToArray(), Detached = command.Detached };
    }

    internal static EmulatorTargetFrozen Freeze(EmulatorSourceProof proof, RuntimePayloadStore blobs)
    {
        RequireControlMode(proof);
        var saved = blobs.PersistPlan(JsonSerializer.SerializeToUtf8Bytes(proof, Options));
        return new() { Selection = proof.Selection, ExtensionId = proof.Lock.ExtensionId, ProviderId = proof.ProviderId ?? throw Invalid(),
            InstalledRevision = proof.InstalledRevision,
            PackageSha256 = proof.Lock.PackageSha256, ActivationId = proof.ActivationId, InstallationId = proof.InstallationId,
            InstanceDirectory = proof.Directory, InstancePhysicalId = proof.Physical, Control = proof.Control,
            Launch = proof.Launch, Quit = proof.Quit, AdbServerPort = proof.AdbTransport?.Port,
            SourceEvidence = new() { RelativePath = saved.RelativePath, SizeBytes = saved.SizeBytes, Sha256 = saved.Sha256 } };
    }

    internal static IReadOnlyList<BlobReference> Require(EmulatorTargetFrozen frozen, ExecutionTargetAndroid android,
        RuntimePayloadStore blobs, bool current)
    {
        var proof = Read(frozen, android, blobs);
        if (current) { if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException(); RequireCurrent(frozen); }
        var reference = new BlobReference(frozen.SourceEvidence.RelativePath, frozen.SourceEvidence.SizeBytes, frozen.SourceEvidence.Sha256);
        return proof.Observations.Prepend(new(proof.Manifest.RelativePath, proof.Manifest.SizeBytes, proof.Manifest.Sha256)).Prepend(reference).ToArray();
    }

    internal static EmulatorSourceProof Read(EmulatorTargetFrozen frozen, ExecutionTargetAndroid android, RuntimePayloadStore blobs)
    {
        var reference = new BlobReference(frozen.SourceEvidence.RelativePath, frozen.SourceEvidence.SizeBytes, frozen.SourceEvidence.Sha256);
        using var stream = blobs.OpenVerified(reference);
        if (stream.Length > StrictJson.MaximumBytes) throw Invalid();
        EmulatorSourceProof proof;
        try { proof = JsonSerializer.Deserialize<EmulatorSourceProof>(stream, Options) ?? throw Invalid(); }
        catch (JsonException error) { throw Invalid(error); }
        if (proof.Format != Format || proof.Version != Version ||
            frozen.ExtensionId != proof.Lock.ExtensionId || frozen.ExtensionId != frozen.Selection.ExtensionId ||
            frozen.ProviderId != proof.ProviderId || frozen.ProviderId != frozen.Selection.ProviderId ||
            frozen.Selection != proof.Selection || frozen.InstallationId != proof.InstallationId || frozen.InstanceDirectory != proof.Directory ||
            frozen.InstancePhysicalId != proof.Physical || frozen.ActivationId != proof.ActivationId || frozen.PackageSha256 != proof.Lock.PackageSha256 ||
            frozen.InstalledRevision != proof.InstalledRevision || android.Endpoint != proof.Endpoint || !Same(android.Tool, proof.Adb) ||
            !Same(frozen.Control, proof.Control) || !SameCommand(frozen.Launch, proof.Launch) ||
            !SameCommand(frozen.Quit, proof.Quit) || frozen.AdbServerPort != proof.AdbTransport?.Port) throw Invalid();
        RequireControlMode(proof);
        if (proof.Selection.Generation != EmulatorSourceLease.Hash(proof.Selection.Vendor + "\n" + proof.InstallationId + "\n" + proof.InstanceIdentity + "\n" +
            proof.Index + "\n" + proof.ControlName + "\n" + EmulatorSourceLease.Identity(new(proof.Physical.VolumeSerial, proof.Physical.FileId)))) throw Invalid();
        return proof;
    }

    [SupportedOSPlatform("windows")]
    internal static void RequireCurrent(EmulatorTargetFrozen frozen)
    {
        var path = PhysicalPathPolicy.NormalizeWithoutLinks(frozen.InstanceDirectory);
        var actual = PhysicalObjectIdentity.Read(path);
        if (actual.VolumeSerial != frozen.InstancePhysicalId.VolumeSerial || actual.FileId != frozen.InstancePhysicalId.FileId) throw new IOException("emulator_instance_generation_changed");
        ExecutionLaunchInputs.RequireImage(frozen.Control);
    }

    internal static bool Same(ExecutionValuesInterpreterImage first, ExecutionValuesInterpreterImage second) =>
        JsonElement.DeepEquals(JsonSerializer.SerializeToElement(first), JsonSerializer.SerializeToElement(second));
    internal static bool SameCommand(EmulatorTargetCommand? first, EmulatorTargetCommand? second) =>
        first is null ? second is null : second is not null && first.Detached == second.Detached && first.Arguments.SequenceEqual(second.Arguments);

    internal static bool RequiresDesktopTransport(EmulatorTargetSelection selection) =>
        string.Equals(selection.Vendor, BlueStacksDesktopInstallation.Vendor, StringComparison.OrdinalIgnoreCase);

    private static void RequireControlMode(EmulatorSourceProof proof)
    {
        if (RequiresDesktopTransport(proof.Selection))
        {
            if (proof is not { Launch: null, Quit: null, AttachedPlayer: { ProcessId: > 0 } player,
                    AdbTransport: { Port: > 0 and <= 65535 and not 5037 } transport } || transport.Identity == Guid.Empty ||
                player.CreatedAtUtc == default || player.CreatedAtUtc.Kind != DateTimeKind.Utc) throw Invalid();
        }
        else if (proof is not { Launch: not null, Quit: not null, AttachedPlayer: null, AdbTransport: null }) throw Invalid();
    }
    private static IOException Invalid(Exception? inner = null) => new("emulator_target_source_unbound", inner);
}
