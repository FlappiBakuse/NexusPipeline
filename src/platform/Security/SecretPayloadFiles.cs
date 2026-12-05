using System.Security.Cryptography;
using System.Runtime.Versioning;
using System.ComponentModel;
using System.Text;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Security;

internal sealed record SecretPayloadIdentity(Guid SecretId, string Scheme, string OwnerSid, string Digest, long SizeBytes);
internal sealed class SecretPayloadLease : IDisposable
{
    private readonly FileStream _held;
    private readonly string? _path;
    private readonly PhysicalObjectIdentity _object;
    private readonly PhysicalObjectIdentity? _parent;
    internal SecretPayloadIdentity Identity { get; }

    internal SecretPayloadLease(SecretPayloadIdentity identity, FileStream held, string? path)
    {
        Identity = identity; _held = held; _path = path;
        _object = PhysicalObjectIdentity.Read(held.SafeFileHandle);
        _parent = path is null ? null : PhysicalObjectIdentity.Read(Path.GetDirectoryName(path)!);
    }

    internal void RequireCurrent()
    {
        if (_path is null || PhysicalPathPolicy.NormalizeWithoutLinks(_path) != _path ||
            PhysicalObjectIdentity.Read(_path) != _object || _held.Length != Identity.SizeBytes ||
            PhysicalObjectIdentity.Read(Path.GetDirectoryName(_path)!) != _parent)
            throw new IOException("secret_payload_object_changed");
    }

    public void Dispose() => _held.Dispose();
}

[SupportedOSPlatform("windows")]
internal sealed class SecretPayloadFiles(RuntimeInstance instance, UserSecretProtector protector)
{
    internal static void CollectStartupCandidates(RuntimeInstance instance, InstanceLease lease)
    {
        lease.VerifyHeld(instance);
        var state = lease.OpenState();
        if (state.Recovery.Reason is not null) return;
        var directory = PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(instance.RuntimeRoot, "secrets", "payloads"));
        if (!Directory.Exists(directory)) return;
        using var parent = StableDirectoryLease.Acquire(directory);
        var parentId = PhysicalObjectIdentity.Read(directory);
        using var connection = state.Open();
        using var referenced = DatabaseConnections.Command(connection, null,
            "SELECT 1 FROM secret_payloads WHERE secret_id=$id;");
        var idParameter = referenced.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Text);
        var files = new SecretPayloadFiles(instance, new());
        foreach (var candidate in Directory.EnumerateFiles(directory, "*.dpapi"))
        {
            var name = Path.GetFileNameWithoutExtension(candidate);
            if (name.Length != 101 || name[36] != '-' || !Guid.TryParseExact(name[..36], "D", out var id) || id == Guid.Empty ||
                !name.StartsWith(id.ToString("D"), StringComparison.Ordinal) || !IsDigest(name[37..])) continue;
            idParameter.Value = id.ToString("D");
            try
            {
                var intent = files.CandidateIntent(id);
                if (!File.Exists(intent)) continue;
                var path = PhysicalPathPolicy.NormalizeWithoutLinks(candidate);
                var length = new FileInfo(path).Length;
                if (length is < 1 or > 1048576) continue;
                using var proof = new FileStream(intent, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (proof.Length is < 1 or > 4096) continue;
                var signed = new byte[checked((int)proof.Length)];
                proof.ReadExactly(signed);
                var evidence = WindowsDataProtection.Transform(signed, files.CandidateEntropy(id), protect: false, maximumOutputBytes: 128);
                if (!evidence.AsSpan().SequenceEqual(CandidateEvidence(name[37..], length))) continue;
                if (referenced.ExecuteScalar() is not null)
                {
                    proof.Dispose();
                    File.Delete(intent);
                    continue;
                }
                var file = new FileObjectDeletion(path, parentId, PhysicalObjectIdentity.Read(path),
                    FileObjectKind.File, length, name[37..]);
                if (PhysicalObjectDeletion.TryDeleteUnreferenced(file, () => referenced.ExecuteScalar() is null))
                {
                    proof.Dispose();
                    File.Delete(intent);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or CryptographicException)
            {
                // Preserve unverified bytes and candidates still held by a writer.
            }
        }
    }

    internal SecretPayloadLease WriteCandidate(SecretFieldKey key, SecretValue value)
    {
        var id = Guid.NewGuid();
        var payload = protector.Protect(instance.InstanceId, id, key, value);
        var identity = new SecretPayloadIdentity(id, payload.ProtectionScheme, payload.OwnerSid, payload.Sha256, payload.Ciphertext.Length);
        var path = PathFor(identity);
        var parent = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(parent);
        using var held = StableDirectoryLease.Acquire(parent);
        var intent = CandidateIntent(id);
        Directory.CreateDirectory(Path.GetDirectoryName(intent)!);
        RuntimeDocumentFile.Replace(intent, WindowsDataProtection.Transform(CandidateEvidence(identity.Digest, identity.SizeBytes),
            CandidateEntropy(id), protect: true, maximumOutputBytes: 1048576), durable: true);
        // lint-allow: PERF_NO_WRITETHROUGH_OR_FSYNC - Make the DPAPI ciphertext durable before publishing its database reference.
        using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            output.Write(payload.Ciphertext.Span);
            // lint-allow: PERF_NO_WRITETHROUGH_OR_FSYNC - Make the DPAPI ciphertext durable before publishing its database reference.
            output.Flush(flushToDisk: true);
        }
        return HoldReadable(identity, key);
    }

    private string CandidateIntent(Guid id) => PhysicalPathPolicy.NormalizeWithoutLinks(
        Path.Combine(instance.RuntimeRoot, "secrets", "candidates", $"{id:D}.proof"));
    private byte[] CandidateEntropy(Guid id) => Encoding.UTF8.GetBytes($"nexus.secret-candidate/1/{instance.InstanceId:D}/{id:D}");
    private static byte[] CandidateEvidence(string digest, long size) => Encoding.UTF8.GetBytes(FormattableString.Invariant($"{digest}:{size}"));

    internal SecretPayloadLease HoldVerified(SecretPayloadIdentity identity, bool trackPath)
        => new(identity, OpenVerified(identity), trackPath ? PathFor(identity) : null);

    internal SecretValue Read(SecretPayloadIdentity identity, SecretFieldKey key)
    {
        using var input = OpenVerified(identity);
        return ReadMaterial(identity, input, key);
    }

    internal SecretPayloadLease HoldReadable(SecretPayloadIdentity identity, SecretFieldKey key)
    {
        var input = OpenVerified(identity);
        try
        {
            using var material = ReadMaterial(identity, input, key);
            return new(identity, input, PathFor(identity));
        }
        catch { input.Dispose(); throw; }
    }

    private SecretValue ReadMaterial(SecretPayloadIdentity identity, FileStream input, SecretFieldKey key)
    {
        var bytes = new byte[checked((int)identity.SizeBytes)];
        input.ReadExactly(bytes);
        return protector.Unprotect(instance.InstanceId, identity.SecretId, key, new(identity.Scheme, identity.OwnerSid, identity.Digest, bytes));
    }

    private FileStream OpenVerified(SecretPayloadIdentity identity)
    {
        Verify(identity);
        var input = new FileStream(PathFor(identity), FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (input.Length != identity.SizeBytes || Convert.ToHexStringLower(SHA256.HashData(input)) != identity.Digest)
                throw new IOException("secret_payload_bytes_unverified");
            input.Position = 0;
            return input;
        }
        catch { input.Dispose(); throw; }
    }

    internal string PathFor(SecretPayloadIdentity identity) => PhysicalPathPolicy.NormalizeWithoutLinks(
        Path.Combine(instance.RuntimeRoot, "secrets", "payloads", $"{identity.SecretId:D}-{identity.Digest}.dpapi"));

    private static void Verify(SecretPayloadIdentity identity)
    {
        if (identity.SecretId == Guid.Empty || identity.SizeBytes is < 1 or > 1048576 || identity.Scheme != UserSecretProtector.Scheme
            || !identity.OwnerSid.StartsWith("S-1-", StringComparison.Ordinal) || !IsDigest(identity.Digest))
            throw new IOException("secret_payload_metadata_unverified");
    }

    private static bool IsDigest(string text) => text.Length == 64 &&
        text.All(character => character is >= 'a' and <= 'f' or >= '0' and <= '9');
}

public enum SecretPreparationPoint { CiphertextFlushed, Published }
public interface ISecretPreparationObserver { void Reached(SecretPreparationPoint point, Guid operationId); }
