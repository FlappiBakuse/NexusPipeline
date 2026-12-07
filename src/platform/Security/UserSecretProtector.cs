using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using NexusPipeline.Core.Secrets;

namespace NexusPipeline.Platform.Security;

public sealed record ProtectedSecretPayload(string ProtectionScheme, string OwnerSid, string Sha256, ReadOnlyMemory<byte> Ciphertext);

[SupportedOSPlatform("windows")]
public sealed class UserSecretProtector
{
    public const string Scheme = "windows-user-dpapi-utf8-v1";

    public ProtectedSecretPayload Protect(Guid instanceId, Guid secretId, SecretFieldKey key, SecretValue value)
    {
        ArgumentNullException.ThrowIfNull(value);
        var entropy = Entropy(instanceId, secretId, key);
        var plaintext = SecretPayloadCodec.Encode(instanceId, secretId, value);
        try
        {
            var ciphertext = WindowsDataProtection.Transform(plaintext, entropy, protect: true, maximumOutputBytes: 1048576);
            using var identity = WindowsIdentity.GetCurrent();
            return new(Scheme, identity.User?.Value ?? throw new IOException("secret_owner_unavailable"),
                Convert.ToHexStringLower(SHA256.HashData(ciphertext)), ciphertext);
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    public SecretValue Unprotect(Guid instanceId, Guid secretId, SecretFieldKey key, ProtectedSecretPayload payload)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (payload.ProtectionScheme != Scheme || payload.OwnerSid != identity.User?.Value || payload.Ciphertext.Length is < 1 or > 1048576 ||
            Convert.ToHexStringLower(SHA256.HashData(payload.Ciphertext.Span)) != payload.Sha256)
            throw new IOException("secret_payload_unverified");
        return Decrypt(instanceId, secretId, key, payload.Ciphertext.ToArray());
    }

    internal SecretValue Decrypt(Guid instanceId, Guid secretId, SecretFieldKey key, byte[] ciphertext)
    {
        var plaintext = WindowsDataProtection.Transform(ciphertext, Entropy(instanceId, secretId, key), protect: false, maximumOutputBytes: 1048576);
        try { return SecretPayloadCodec.Decode(instanceId, secretId, plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private static byte[] Entropy(Guid instanceId, Guid secretId, SecretFieldKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (instanceId == Guid.Empty || secretId == Guid.Empty) throw new ArgumentException("secret_protection_identity_invalid");
        return Encoding.UTF8.GetBytes($"nexus.secret.protection/1/{instanceId:D}/{key.OwnerKind}/{key.ExtensionId ?? key.OwnerInstanceId?.ToString("D") ?? key.SubjectId.ToString("D")}/{key.SubjectId:D}/{key.Field}/{secretId:D}");
    }
}
