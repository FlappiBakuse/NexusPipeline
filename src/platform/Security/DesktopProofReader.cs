using System.Security.Cryptography;
using System.Formats.Asn1;
using System.Runtime.InteropServices;
using System.Text.Json;
using NexusPipeline.Platform.Serialization;
using Windows.Security.Cryptography.Core;

namespace NexusPipeline.Platform.Security;

public sealed class DesktopProofReader(ContractReader contracts)
{
    public JsonDocument Read(ReadOnlyMemory<byte> bytes, string trustedVerificationKey, string payloadSchema)
    {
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
            return contracts.Read(payload, payloadSchema);
        }
        catch (Exception exception) when (exception is FormatException or CryptographicException or ArgumentException or COMException)
        {
            throw new JsonException("desktop_response_proof_invalid", exception);
        }
    }
}
