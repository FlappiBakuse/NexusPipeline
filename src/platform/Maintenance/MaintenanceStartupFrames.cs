using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Execution;

namespace NexusPipeline.Platform.Maintenance;

internal sealed record MaintenanceStartupBinding(Guid InstanceId, Guid OperationId, Guid JournalId, Guid HandoffId,
    BlobReference Plan, BlobReference Source);
internal sealed record MaintenanceStartupChallenge(string Format, int Version, string Kind,
    MaintenanceStartupBinding Binding, string Nonce, long CandidateJobHandle, long HelperJobHandle);
internal sealed record MaintenanceStartupReply(string Format, int Version, string Kind,
    MaintenanceStartupBinding Binding, string Nonce, Guid StartupGeneration, BlobReference Receipt);

internal static class MaintenanceStartupFrames
{
    internal const string Format = "nexus.maintenance.startup-channel";
    internal const int MaximumBytes = 65536;
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true
    };

    internal static MaintenanceStartupChallenge Challenge(MaintenanceStartupBinding binding, long candidateJobHandle, long helperJobHandle) =>
        new(Format, 1, "challenge", binding, Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), candidateJobHandle, helperJobHandle);

    internal static byte[] Encode(MaintenanceStartupChallenge value)
    { Require(value); return BoundedJson.Serialize(value, Options); }
    internal static byte[] Encode(MaintenanceStartupReply value)
    { Require(value); return BoundedJson.Serialize(value, Options); }

    internal static MaintenanceStartupChallenge ReadChallenge(byte[] bytes)
    {
        var value = Read<MaintenanceStartupChallenge>(bytes); Require(value); return value;
    }

    internal static MaintenanceStartupReply ReadReply(byte[] bytes)
    {
        var value = Read<MaintenanceStartupReply>(bytes); Require(value); return value;
    }

    private static T Read<T>(byte[] bytes) where T : class
    {
        if (bytes.Length is < 1 or > MaximumBytes) throw Invalid();
        using var document = StrictJson.Parse(bytes);
        var value = StrictJson.DecodeExact<T>(document.RootElement, Options) ?? throw Invalid();
        return value;
    }

    internal static void Require(MaintenanceStartupChallenge value)
    {
        if (value is null || value.Format != Format || value.Version != 1 || value.Kind != "challenge" || !Hex(value.Nonce) ||
            value.CandidateJobHandle <= 0 || value.HelperJobHandle <= 0) throw Invalid();
        Require(value.Binding);
    }

    private static void Require(MaintenanceStartupReply value)
    {
        if (value is null || value.Format != Format || value.Version != 1 || value.Kind != "prepared" ||
            !Hex(value.Nonce) || value.StartupGeneration == Guid.Empty) throw Invalid();
        Require(value.Binding); RequirePlan(value.Receipt);
    }

    internal static void Require(MaintenanceStartupBinding binding)
    {
        if (binding is null || binding.InstanceId == Guid.Empty || binding.OperationId == Guid.Empty ||
            binding.JournalId == Guid.Empty || binding.HandoffId == Guid.Empty) throw Invalid();
        RequirePlan(binding.Plan); RequirePlan(binding.Source);
    }

    private static void RequirePlan(BlobReference reference)
    {
        if (reference is null || reference.SizeBytes is < 1 or > StrictJson.MaximumBytes || !Hex(reference.Sha256) ||
            reference.RelativePath != $"blobs/plans/{reference.Sha256}.json") throw Invalid();
    }
    private static bool Hex(string value) => value is { Length: 64 } && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    internal static async Task WriteAsync(Stream stream, byte[] bytes, CancellationToken cancellation)
    {
        if (bytes.Length is < 1 or > MaximumBytes) throw Invalid();
        var prefix = new byte[4]; BinaryPrimitives.WriteInt32LittleEndian(prefix, bytes.Length);
        await stream.WriteAsync(prefix, cancellation).ConfigureAwait(false);
        await stream.WriteAsync(bytes, cancellation).ConfigureAwait(false);
        await stream.FlushAsync(cancellation).ConfigureAwait(false);
    }

    internal static async Task<byte[]> ReadAsync(Stream stream, CancellationToken cancellation)
    {
        var prefix = new byte[4]; await stream.ReadExactlyAsync(prefix, cancellation).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(prefix);
        if (length is < 1 or > MaximumBytes) throw Invalid();
        var bytes = new byte[length]; await stream.ReadExactlyAsync(bytes, cancellation).ConfigureAwait(false); return bytes;
    }

    private static IOException Invalid() => new("maintenance_startup_frame_invalid");
}

internal sealed class MaintenanceDatabaseAdmission(RuntimeInstance instance, ContractReader contracts, PayloadApplyRoots roots,
    UpdateReleaseTrust trust, MaintenanceStartupBinding binding, JournalPhase expectedPhase, Action requireCurrentPeer,
    Action<SqliteConnection, SqliteTransaction> requireInspectedBinding)
    : IDatabaseStartupAdmission
{
    public void Verify(DatabaseInspection inspection)
    {
        requireCurrentPeer(); MaintenanceStartupFrames.Require(binding);
        if (binding.InstanceId != instance.InstanceId || expectedPhase is not (JournalPhase.Prepared or JournalPhase.Applied or JournalPhase.Committed))
            throw Invalid();
        var snapshot = new JournalStartupAdmission(instance, contracts, roots, trust, null).VerifyContents(inspection);
        var own = snapshot.Journals.SingleOrDefault(item => item.JournalId == binding.JournalId) ?? throw Invalid();
        if (own.Kind != JournalKind.UpdateApply || own.Phase != expectedPhase || own.OperationId != binding.OperationId ||
            own.PlanPath != binding.Plan.RelativePath || own.PlanDigest != binding.Plan.Sha256 ||
            snapshot.Journals.Any(item => item.JournalId != own.JournalId && item.Phase != JournalPhase.Committed) ||
            snapshot.Isolations.Any(item => item.JournalId != own.JournalId)) throw Invalid();
        // A SQLite reader can change SHM; all SQL checks must use the frozen copy during admission.
        using var connection = DatabaseConnections.Open(Path.Combine(inspection.DiagnosticCopyRoot, "nexus.db"), readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        requireInspectedBinding(connection, transaction);
        transaction.Commit();
        requireCurrentPeer();
    }
    private static IOException Invalid() => new("maintenance_database_admission_unbound");
}

internal static class MaintenanceDiagnostic
{
    internal static void Record(RuntimeInstance? instance, Guid operationId, string component, string stage, Exception? error,
        Exception? cleanup, int? exitCode)
    {
        if (instance is null || operationId == Guid.Empty) return;
        if (component is not ("startup" or "helper" or "controller" or "restart") || stage.Length is < 1 or > 40 ||
            stage.Any(value => !(char.IsAsciiLetterOrDigit(value) || value == '-'))) throw new ArgumentException("Invalid maintenance stage");
        try
        {
            var code = error is null ? null : error.Message.Length is > 0 and <= 120 &&
                (error.Message.StartsWith("maintenance_", StringComparison.Ordinal) ||
                 error.Message.StartsWith("host_restart_", StringComparison.Ordinal)) && error.Message.All(value =>
                value is >= 'a' and <= 'z' or >= '0' and <= '9' or '_') ? error.Message : "startup_failed";
            var text = JsonSerializer.Serialize(new { instance.InstanceId, operationId, component, stage, code,
                errorType = error?.GetType().Name, errorCode = error?.HResult,
                causes = error is null ? null : ExecutionFailureTrace.Describe(error, false),
                cleanup = cleanup is null ? null : ExecutionFailureTrace.Describe(cleanup, false), exitCode,
                calls = error is null ? null : new System.Diagnostics.StackTrace(error, false).GetFrames()
                    .Select(frame => frame.GetMethod()).Where(method => method?.DeclaringType?.Namespace?.StartsWith(
                        "NexusPipeline.", StringComparison.Ordinal) == true)
                    .Select(method => method!.DeclaringType!.FullName + "." + method.Name).Take(12).ToArray(),
                processId = Environment.ProcessId, recordedAt = DateTimeOffset.UtcNow },
                new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
            new RuntimeDiagnosticLog(instance, maintenance: true).Append(text, newLine: true);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException) { }
    }
}
