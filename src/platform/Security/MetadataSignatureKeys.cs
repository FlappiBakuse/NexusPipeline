using System.Collections.Immutable;
using System.Formats.Asn1;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Core;

namespace NexusPipeline.Platform.Security;

internal sealed class MetadataSignatureKeys
{
    private readonly ImmutableDictionary<string, CryptographicKey> _keys;
    private readonly Func<IOException> _rejection;

    internal MetadataSignatureKeys(IReadOnlyDictionary<string, byte[]> publicKeys, Func<IOException> rejection)
    {
        _rejection = rejection;
        if (publicKeys.Count is < 1 or > 8) throw rejection();
        var keys = ImmutableDictionary.CreateBuilder<string, CryptographicKey>(StringComparer.Ordinal);
        foreach (var (id, bytes) in publicKeys)
        {
            if (id is not { Length: >= 2 and <= 80 } || id[0] is not (>= 'a' and <= 'z') ||
                id.Any(character => character is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')) ||
                bytes.Length is < 1 or > 1024) throw rejection();
            var owned = bytes.ToArray();
            try
            {
                keys.Add(id, ImportP256(owned));
            }
            catch (Exception error) when (error is CryptographicException or AsnContentException or COMException)
            { throw rejection(); }
        }
        _keys = keys.ToImmutable();
    }

    internal static CryptographicKey ImportP256(byte[] owned)
    {
        var spki = PublicKey.CreateFromSubjectPublicKeyInfo(owned, out var read);
        if (read != owned.Length || spki.Oid.Value != "1.2.840.10045.2.1" ||
            spki.EncodedParameters is not { } parameters) throw new CryptographicException("Unexpected public key");
        var curve = new AsnReader(parameters.RawData, AsnEncodingRules.DER);
        if (curve.ReadObjectIdentifier() != ECCurve.NamedCurves.nistP256.Oid.Value || curve.HasData)
            throw new CryptographicException("Unexpected curve");
        var provider = AsymmetricKeyAlgorithmProvider.OpenAlgorithm(AsymmetricAlgorithmNames.EcdsaP256Sha256);
        var key = provider.ImportPublicKey(CryptographicBuffer.CreateFromByteArray(owned),
            CryptographicPublicKeyBlobType.X509SubjectPublicKeyInfo);
        return key.KeySize == 256 ? key : throw new CryptographicException("Unexpected key size");
    }

    internal static bool VerifyP256(CryptographicKey key, ReadOnlySpan<byte> original, ReadOnlySpan<byte> signature)
    {
        var hash = CryptographicBuffer.CreateFromByteArray(SHA256.HashData(original));
        return signature.Length == 64 && CryptographicEngine.VerifySignatureWithHashInput(key, hash,
            CryptographicBuffer.CreateFromByteArray(signature.ToArray()));
    }

    internal void Verify(string keyId, ReadOnlySpan<byte> original, ReadOnlySpan<byte> signature)
    {
        if (signature.Length != 64 || !_keys.TryGetValue(keyId, out var key)) throw _rejection();
        if (!VerifyP256(key, original, signature)) throw _rejection();
    }
}
