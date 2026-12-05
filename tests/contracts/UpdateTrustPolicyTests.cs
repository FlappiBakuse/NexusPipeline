using System.Security.Cryptography;
using NexusPipeline.Platform.Maintenance;
using Xunit;

namespace NexusPipeline.ContractTests;

public sealed class UpdateTrustPolicyTests
{
    [Theory]
    [InlineData("", false)]
    [InlineData("0.18.0-alpha.1", false)]
    [InlineData("abc", false)]
    [InlineData("0.19.0\n", false)]
    [InlineData("0.18.0-rc.1", true)]
    [InlineData("0.19.0", true)]
    public void ValidatesReaderVersionAtConstruction(string readerVersion, bool valid)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        UpdateTrustPolicy Create() => new(new Dictionary<string, byte[]> { ["test"] = key.ExportSubjectPublicKeyInfo() },
            new("https://updates.example.test/feed/"), new("https://store.example.test/catalog/"),
            [new("https://assets.example.test/releases/")], 1, 1, readerVersion, "production");

        if (valid)
            Assert.Equal(readerVersion, Create().ReaderVersion);
        else
            Assert.Equal("update_trust_unavailable", Assert.Throws<IOException>(() => Create()).Message);
    }
}
