using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Security;

internal sealed record SecretPayloadIdentity(Guid SecretId, string Scheme, string OwnerSid, string Digest, long SizeBytes);

internal sealed class SecretPayloadLease(SecretPayloadIdentity identity, FileStream held, string? path) : IDisposable
{
    private readonly PhysicalObjectIdentity? _object = path is null ? null : PhysicalObjectIdentity.Read(held.SafeFileHandle);
    internal SecretPayloadIdentity Identity { get; } = identity;

    internal void RequireCurrent()
    {
        if (path is null || PathGuard.Resolve(Path.GetDirectoryName(path)!, path) != path ||
            PhysicalObjectIdentity.Read(path) != _object || held.Length != Identity.SizeBytes)
            throw new IOException("secret_payload_object_changed");
    }

    public void Dispose() => held.Dispose();
}

[SupportedOSPlatform("windows")]
internal sealed class SecretPayloadFiles(RuntimeInstance instance, UserSecretProtector protector)
{
    private string PathFor(Guid id) => id == Guid.Empty ? throw new ArgumentException("secret_id_invalid") :
        PathGuard.Resolve(instance.RuntimeRoot, $"secrets/{id:D}.dpapi");

    internal string PathFor(SecretPayloadIdentity identity) => PathFor(identity.SecretId);

    internal SecretPayloadLease WriteCandidate(SecretFieldKey key, SecretValue value)
    {
        var id = Guid.NewGuid();
        var payload = protector.Protect(instance.InstanceId, id, key, value);
        return WriteCandidate(id, payload);
    }

    internal SecretPayloadLease WriteCandidate(Guid id, ProtectedSecretPayload payload)
    {
        var path = PathFor(id);
        if (File.Exists(path)) throw new IOException("secret_candidate_path_occupied");
        var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (output)
            {
                output.Write(payload.Ciphertext.Span);
                // lint-allow: PERF_NO_WRITETHROUGH_OR_FSYNC - persist new ciphertext before committing its reference and reclaiming its predecessor
                output.Flush(flushToDisk: true);
            }
            return HoldVerified(new(id, payload.ProtectionScheme, payload.OwnerSid, payload.Sha256, payload.Ciphertext.Length), true);
        }
        catch { Delete(id); throw; }
    }

    internal SecretValue Read(Guid id, SecretFieldKey key)
    {
        using var input = Open(id);
        return protector.Decrypt(instance.InstanceId, id, key, ReadBytes(input));
    }

    internal SecretValue Read(SecretPayloadIdentity identity, SecretFieldKey key)
    {
        using var input = Open(identity.SecretId);
        return protector.Unprotect(instance.InstanceId, identity.SecretId, key,
            new(identity.Scheme, identity.OwnerSid, identity.Digest, ReadBytes(input)));
    }

    internal SecretPayloadLease Hold(Guid id)
    {
        var input = Open(id);
        try
        {
            using var user = WindowsIdentity.GetCurrent();
            var identity = new SecretPayloadIdentity(id, UserSecretProtector.Scheme,
                user.User?.Value ?? throw new IOException("secret_owner_unavailable"),
                Convert.ToHexStringLower(SHA256.HashData(input)), input.Length);
            return new(identity, input, PathFor(id));
        }
        catch { input.Dispose(); throw; }
    }

    internal SecretPayloadLease HoldVerified(SecretPayloadIdentity identity, bool trackPath)
    {
        var input = Open(identity.SecretId);
        try
        {
            if (input.Length != identity.SizeBytes || Convert.ToHexStringLower(SHA256.HashData(input)) != identity.Digest)
                throw new IOException("secret_payload_bytes_unverified");
            return new(identity, input, trackPath ? PathFor(identity.SecretId) : null);
        }
        catch { input.Dispose(); throw; }
    }

    internal SecretPayloadLease HoldReadable(SecretPayloadIdentity identity, SecretFieldKey key)
    {
        var hold = HoldVerified(identity, true);
        try { using var value = Read(identity, key); return hold; }
        catch { hold.Dispose(); throw; }
    }

    private FileStream Open(Guid id) => new(PathFor(id), FileMode.Open, FileAccess.Read, FileShare.Read);

    private static byte[] ReadBytes(FileStream input)
    {
        if (input.Length is < 1 or > 1048576) throw new IOException("secret_payload_size_invalid");
        var bytes = new byte[input.Length];
        input.ReadExactly(bytes);
        return bytes;
    }

    internal void Reclaim(NexusStateDatabase database, Guid? id)
    {
        if (id is null) return;
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var referenced = References(connection);
        Reclaim(referenced, id.Value);
    }

    private static SqliteCommand References(SqliteConnection connection) => DatabaseConnections.Command(connection, null,
        "SELECT 1 FROM main.secrets WHERE secret_id=$0 UNION ALL SELECT 1 FROM main.secret_payloads WHERE secret_id=$0 LIMIT 1;", "");

    private void Reclaim(SqliteCommand referenced, Guid id)
    {
        referenced.Parameters[0].Value = id.ToString("D");
        if (referenced.ExecuteScalar() is null) Delete(id);
    }

    private void Delete(Guid id)
    {
        try { File.Delete(PathFor(id)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A reader may still hold the ciphertext.
        }
    }
}

public enum SecretPreparationPoint { CiphertextFlushed, Published }
public interface ISecretPreparationObserver { void Reached(SecretPreparationPoint point, Guid operationId); }
