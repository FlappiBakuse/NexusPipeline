using System.Security.Cryptography;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Core;
using System.Formats.Asn1;
using System.Runtime.InteropServices;
using System.Text.Json;
using NexusPipeline.Platform.Serialization;

namespace NexusPipeline.Platform.Security;

public sealed class DesktopResponseSigner : IDisposable
{
    private CryptographicKey? _key = AsymmetricKeyAlgorithmProvider.OpenAlgorithm(
        AsymmetricAlgorithmNames.EcdsaP256Sha256).CreateKeyPair(256);
    private readonly object _gate = new();
    public string VerificationKeyBase64 { get; }

    public DesktopResponseSigner() => VerificationKeyBase64 = CryptographicBuffer.EncodeToBase64String(
        _key!.ExportPublicKey(CryptographicPublicKeyBlobType.X509SubjectPublicKeyInfo));

    public object Sign(ReadOnlySpan<byte> payload)
    {
        if (payload.Length is 0 or > 12288) throw new ArgumentException("Desktop response size is outside the signed envelope limit");
        byte[] signature;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_key is null, this);
            var signed = CryptographicEngine.SignHashedData(_key, CryptographicBuffer.CreateFromByteArray(SHA256.HashData(payload)));
            CryptographicBuffer.CopyToByteArray(signed, out signature);
        }
        return new
        {
            format = "nexus.desktop.proof", version = 1, algorithm = "ES256",
            payloadBase64 = Convert.ToBase64String(payload), signatureBase64 = Convert.ToBase64String(signature)
        };
    }

    public void Dispose() { lock (_gate) _key = null; }
}

public sealed class DesktopProofReader(ContractReader contracts)
{
    public JsonDocument Read(ReadOnlyMemory<byte> bytes, string trustedVerificationKey, string payloadSchema)
    {
        // lint-allow: PERF_NO_RUNTIME_JSON_SCHEMA - Validate the untrusted desktop proof envelope before signature verification.
        using var proof = contracts.Read(bytes, "desktop-proof.schema.json");
        try
        {
            if (trustedVerificationKey.Length is 0 or > 256) throw new JsonException("desktop_verification_key_invalid");
            var publicKey = Convert.FromBase64String(trustedVerificationKey);
            CryptographicKey key;
            try { key = MetadataSignatureKeys.ImportP256(publicKey); }
            catch (Exception error) when (error is CryptographicException or AsnContentException or COMException)
            { throw new JsonException("desktop_verification_key_invalid", error); }
            var payload = Convert.FromBase64String(proof.RootElement.GetProperty("payloadBase64").GetString()!);
            var signature = Convert.FromBase64String(proof.RootElement.GetProperty("signatureBase64").GetString()!);
            if (!MetadataSignatureKeys.VerifyP256(key, payload, signature))
                throw new JsonException("desktop_response_proof_invalid");
            // lint-allow: PERF_NO_RUNTIME_JSON_SCHEMA - Validate the signed desktop response's external protocol payload before returning it.
            return contracts.Read(payload, payloadSchema);
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or ArgumentException or COMException)
        {
            throw new JsonException("desktop_response_proof_invalid", exception);
        }
    }
}
