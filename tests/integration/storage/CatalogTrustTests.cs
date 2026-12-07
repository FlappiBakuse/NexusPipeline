using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Extensibility;
using NexusPipeline.Platform.Extensions;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.Core;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class CatalogTrustTests
{
    [Fact(DisplayName = "The Fixed Catalog Fixture Signs For The Configured Test Host Trust")]
    public void SignsForConfiguredHost()
    {
        using var fixture = new ExtensionCatalogFixture(useHostTestTrust: true);
        var bytes = fixture.Signed();
        var verifier = new ExtensionCatalogVerifier(fixture.Contracts, ExtensionReleaseTrust.Configured()!.Policy);
        var catalog = verifier.Verify(bytes.Pointer, bytes.Catalog, bytes.Signature, ExtensionStoreChannel.Stable);
        Assert.Equal("fixture-only", catalog.KeyId);
    }

    [Theory]
    [InlineData("0.19.0", "0.19.0", true)]
    [InlineData("0.19.0", "0.20.0", false)]
    [InlineData("0.19.0-rc.1", "0.19.0-beta.2", true)]
    [InlineData("0.19.0-rc.1", "0.19.0-rc.1", true)]
    [InlineData("0.19.0-rc.1", "0.19.0", false)]
    public void AppliesSameHostVersionToCatalogAndManifest(string hostVersion, string minimum, bool allowed)
    {
        using var fixture = new ExtensionCatalogFixture();
        var verifier = fixture.NewVerifier(fixture.Signer.ExportSubjectPublicKeyInfo(), hostVersion: hostVersion);
        var signed = fixture.Signed(edit: document => document["entries"]![0]!["minHostVersion"] = minimum);
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "nexus.extension.manifest", version = 1, extensionId = "fixture-plugin",
            artifactName = "FixturePlugin", displayName = "Fixture plugin", packageVersion = "0.5.0",
            kind = "managed-code", minHostVersion = minimum, sdkVersion = SdkIdentity.Version,
            contractFingerprint = SdkIdentity.ContractFingerprint, capabilities = Array.Empty<string>(),
            permissions = new { }, managed = new { entryAssembly = "Fixture.dll", entryType = "Fixture.Extension" }
        });
        var admission = new ExtensionManifestAdmission(fixture.Contracts, hostVersion);
        VerifiedExtensionCatalog Refresh() => verifier.Verify(signed.Pointer, signed.Catalog, signed.Signature, ExtensionStoreChannel.Stable);

        if (allowed)
        {
            var catalog = Refresh();
            fixture.NewStore(verifier).Accept(Guid.NewGuid(), "fixture", catalog);
            Assert.Equal(minimum, Assert.Single(catalog.Entries).MinHostVersion);
            Assert.Equal(minimum, admission.ReadCurrent(manifest, "fixture-plugin").MinHostVersion);
        }
        else
        {
            Assert.Equal("extension_catalog_signature_invalid", Assert.Throws<IOException>(() => Refresh()).Message);
            Assert.Equal("extension_host_version_unsupported",
                Assert.Throws<JsonException>(() => admission.ReadCurrent(manifest, "fixture-plugin")).Message);
        }
    }

    [Fact(DisplayName = "Catalog Trust Requires A Complete P256 SubjectPublicKeyInfo")]
    [SupportedOSPlatform("windows10.0.10240")]
    public void RejectsInvalidPublicKeys()
    {
        using var fixture = new ExtensionCatalogFixture();
        var spki = fixture.Signer.ExportSubjectPublicKeyInfo();
        Assert.Throws<IOException>(() => fixture.NewVerifier([..spki, 0]));
        var provider = AsymmetricKeyAlgorithmProvider.OpenAlgorithm(AsymmetricAlgorithmNames.EcdsaP384Sha384);
        var wrongKey = provider.CreateKeyPair(384).ExportPublicKey(CryptographicPublicKeyBlobType.X509SubjectPublicKeyInfo);
        CryptographicBuffer.CopyToByteArray(wrongKey, out var encoded);
        Assert.Throws<IOException>(() => fixture.NewVerifier(encoded));
    }

    [Theory(DisplayName = "Original Bytes Current Key And Strict Wire All Remain Required")]
    [InlineData("byte")]
    [InlineData("signed-byte")]
    [InlineData("key")]
    [InlineData("algorithm")]
    [InlineData("encoding")]
    [InlineData("der")]
    [InlineData("missing")]
    [InlineData("bom")]
    [InlineData("channel")]
    public void RequiresCurrentTrust(string fault)
    {
        using var fixture = new ExtensionCatalogFixture();
        var bytes = fixture.Signed(); _ = fixture.Verify(bytes);
        var invalid = fault switch
        {
            "signed-byte" => TamperSignedBytes(bytes),
            "byte" => bytes with { Catalog = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes.Catalog) + " ") },
            "key" => bytes with { Signature = ExtensionCatalogFixture.Edit(bytes.Signature, "keyId", JsonValue.Create("unknown-key")) },
            "algorithm" => bytes with { Signature = ExtensionCatalogFixture.Edit(bytes.Signature, "algorithm", JsonValue.Create("ecdsa-p384-sha384")) },
            "encoding" => bytes with { Signature = ExtensionCatalogFixture.Edit(bytes.Signature, "encoding", JsonValue.Create("base64-der")) },
            "der" => bytes with { Signature = ExtensionCatalogFixture.Edit(bytes.Signature, "signature", JsonValue.Create(Convert.ToBase64String(
                fixture.Signer.SignData(bytes.Catalog, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)))) },
            "missing" => bytes with { Signature = [] },
            "bom" => bytes with { Catalog = new byte[] { 0xef, 0xbb, 0xbf }.Concat(bytes.Catalog).ToArray() },
            _ => bytes
        };
        if (fault == "channel") Assert.Throws<IOException>(() => fixture.Verify(bytes, ExtensionStoreChannel.Develop));
        else Assert.Throws<IOException>(() => fixture.Verify(invalid));
        Assert.Equal(0, fixture.Count("extension_catalog_acceptances"));
    }

    private static SignedCatalogBytes TamperSignedBytes(SignedCatalogBytes bytes)
    {
        var changed = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(bytes.Catalog) + " ");
        return bytes with { Catalog = changed, Pointer = ExtensionCatalogFixture.Edit(bytes.Pointer,
            "catalogSha256", JsonValue.Create(Convert.ToHexStringLower(SHA256.HashData(changed)))) };
    }

    [Theory(DisplayName = "Valid Signatures Cannot Authorize Duplicate Identity Or An Unapproved Source")]
    [InlineData("duplicate-id")]
    [InlineData("artifact-case")]
    [InlineData("foreign-url")]
    [InlineData("credentials")]
    [InlineData("unsupported-host")]
    public void RejectsUnapprovedSources(string fault)
    {
        using var fixture = new ExtensionCatalogFixture();
        var bytes = fixture.Signed(edit: catalog =>
        {
            var items = catalog["entries"]!.AsArray(); var first = items[0]!.AsObject();
            if (fault is "duplicate-id" or "artifact-case")
            {
                var other = first.DeepClone().AsObject();
                if (fault == "artifact-case") { other["extensionId"] = "other-plugin"; other["artifactName"] = "fixtureplugin"; }
                items.Add(other);
            }
            else if (fault == "unsupported-host") first["minHostVersion"] = "99.0.0";
            else first["artifact"]!["url"] = fault == "credentials"
                ? "https://user:password@assets.example.test/releases/download/a.zip"
                : "https://other.example.test/releases/download/a.zip";
        });
        Assert.Throws<IOException>(() => fixture.Verify(bytes));
        Assert.Equal(0, fixture.Count("operations"));
    }

    [Fact(DisplayName = "Verification Freezes The Caller Buffers And The Configured Public Key")]
    public void FreezesTrustInputs()
    {
        using var fixture = new ExtensionCatalogFixture();
        var bytes = fixture.Signed();
        var spki = fixture.Signer.ExportSubjectPublicKeyInfo(); var verifier = fixture.NewVerifier(spki);
        Array.Fill(spki, (byte)0);
        var verified = verifier.Verify(bytes.Pointer, bytes.Catalog, bytes.Signature, ExtensionStoreChannel.Stable);
        Array.Fill(bytes.Pointer, (byte)0); Array.Fill(bytes.Catalog, (byte)0); Array.Fill(bytes.Signature, (byte)0);
        var returned = verified.CatalogBytes(); Array.Fill(returned, (byte)0);
        Assert.Equal(verified.Identity, fixture.Store.Accept(Guid.NewGuid(), "fixture", verified).Identity);
        Assert.Equal(verified.Identity, fixture.Store.ReadCached(ExtensionStoreChannel.Stable)!.Identity);
        Assert.Equal("fixture-plugin", Assert.Single(verified.Entries).ExtensionId);
    }
}
