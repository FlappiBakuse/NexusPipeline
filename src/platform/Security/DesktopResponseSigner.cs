using System.Security.Cryptography;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Core;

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
