using System.Security.Cryptography;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Core;
using System.Formats.Asn1;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    public JsonDocument Read(ReadOnlyMemory<byte> bytes, string trustedVerificationKey)
    {
        var proof = contracts.Read<DesktopProof>(bytes);
        try
        {
            if (proof.Format != "nexus.desktop.proof" || proof.Version != 1 || proof.Algorithm != "ES256" ||
                proof.PayloadBase64.Length is < 4 or > 16384 || proof.SignatureBase64.Length != 88)
                throw new JsonException("desktop_response_proof_invalid");
            if (trustedVerificationKey.Length is 0 or > 256) throw new JsonException("desktop_verification_key_invalid");
            var publicKey = Convert.FromBase64String(trustedVerificationKey);
            CryptographicKey key;
            try { key = MetadataSignatureKeys.ImportP256(publicKey); }
            catch (Exception error) when (error is CryptographicException or AsnContentException or COMException)
            { throw new JsonException("desktop_verification_key_invalid", error); }
            var payload = Convert.FromBase64String(proof.PayloadBase64);
            var signature = Convert.FromBase64String(proof.SignatureBase64);
            if (Convert.ToBase64String(payload) != proof.PayloadBase64 ||
                Convert.ToBase64String(signature) != proof.SignatureBase64 || signature.Length != 64 ||
                !MetadataSignatureKeys.VerifyP256(key, payload, signature))
                throw new JsonException("desktop_response_proof_invalid");
            return StrictJson.Parse(payload);
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or ArgumentException or COMException)
        {
            throw new JsonException("desktop_response_proof_invalid", exception);
        }
    }

    private sealed record DesktopProof
    {
        [JsonPropertyName("format")]
        public required string Format { get; init; }
        [JsonPropertyName("version")]
        public required long Version { get; init; }
        [JsonPropertyName("algorithm")]
        public required string Algorithm { get; init; }
        [JsonPropertyName("payloadBase64")]
        public required string PayloadBase64 { get; init; }
        [JsonPropertyName("signatureBase64")]
        public required string SignatureBase64 { get; init; }
    }
}
