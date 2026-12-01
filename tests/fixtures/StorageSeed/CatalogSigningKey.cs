using System.Buffers.Binary;
using System.Security.Cryptography;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Core;

namespace NexusPipeline.StorageTests;

// Keep fixture keys in the CNG primitive provider. The base ECDsa class handles
// PKCS#8 decoding, SPKI encoding and P1363/DER signature conversion.
internal sealed class CatalogSigningKey : ECDsa
{
    private readonly AsymmetricKeyAlgorithmProvider _provider =
        AsymmetricKeyAlgorithmProvider.OpenAlgorithm(AsymmetricAlgorithmNames.EcdsaP256Sha256);
    private CryptographicKey? _key;
    private CryptographicKey Key => _key ?? throw new ObjectDisposedException(nameof(CatalogSigningKey));

    internal CatalogSigningKey(bool useHostTestTrust = false)
    {
        KeySizeValue = 256;
        if (useHostTestTrust)
        {
            var fixture = UpdateSourceSeed.TestSigningKey();
            try
            {
                ImportPkcs8PrivateKey(fixture, out var read);
                if (read != fixture.Length) throw new CryptographicException("Invalid fixture key");
            }
            finally { CryptographicOperations.ZeroMemory(fixture); }
        }
        else _key = _provider.CreateKeyPair(256);
    }

    public override byte[] SignHash(byte[] hash)
    {
        var signature = CryptographicEngine.SignHashedData(Key, CryptographicBuffer.CreateFromByteArray(hash));
        CryptographicBuffer.CopyToByteArray(signature, out var bytes);
        return bytes;
    }

    public override bool VerifyHash(byte[] hash, byte[] signature) =>
        CryptographicEngine.VerifySignatureWithHashInput(Key, CryptographicBuffer.CreateFromByteArray(hash),
            CryptographicBuffer.CreateFromByteArray(signature));

    public override ECParameters ExportParameters(bool includePrivateParameters)
    {
        if (includePrivateParameters) throw new NotSupportedException("Fixture exports only public keys");
        CryptographicBuffer.CopyToByteArray(Key.ExportPublicKey(CryptographicPublicKeyBlobType.BCryptPublicKey), out var blob);
        // BCRYPT_ECCKEY_BLOB for ECDSA P-256: header, 32-byte X and 32-byte Y.
        if (blob.Length != 72 || !blob.AsSpan(0, 4).SequenceEqual("ECS1"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(blob.AsSpan(4)) != 32) throw new CryptographicException();
        return new() { Curve = ECCurve.NamedCurves.nistP256, Q = new() { X = blob[8..40], Y = blob[40..] } };
    }

    public override void ImportParameters(ECParameters parameters)
    {
        if (parameters.Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value ||
            parameters.Q.X is not { Length: 32 } x || parameters.Q.Y is not { Length: 32 } y ||
            parameters.D is not { Length: 32 } d) throw new CryptographicException("Invalid P-256 fixture key");
        var blob = new byte[104];
        try
        {
            "ECS2"u8.CopyTo(blob);
            BinaryPrimitives.WriteUInt32LittleEndian(blob.AsSpan(4), 32);
            x.CopyTo(blob, 8); y.CopyTo(blob, 40); d.CopyTo(blob, 72);
            _key = _provider.ImportKeyPair(CryptographicBuffer.CreateFromByteArray(blob),
                CryptographicPrivateKeyBlobType.BCryptPrivateKey);
        }
        finally { CryptographicOperations.ZeroMemory(blob); }
    }

    protected override void Dispose(bool disposing)
    {
        _key = null;
        base.Dispose(disposing);
    }
}
