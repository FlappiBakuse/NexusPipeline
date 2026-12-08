using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Security;
using Xunit;

namespace NexusPipeline.WindowsTests;

public sealed class SecretProtectorTests
{
    [Theory(DisplayName = "Actual Windows User Protection Round Trips Only Through The Bound Cipher Payload")]
    [InlineData("ascii")]
    [InlineData("unicode")]
    [InlineData("maximum")]
    public void RoundTripsCiphertext(string kind)
    {
        var text = kind switch
        {
            "ascii" => "fixture-only-token-018",
            "unicode" => "验收凭据-世界-🎮-fixture-only",
            _ => new string('测', 65536)
        };
        var protector = new UserSecretProtector();
        var instance = Guid.NewGuid();
        var secret = Guid.NewGuid();
        var subject = Guid.NewGuid();
        var key = new SecretFieldKey("fixture-extension", subject, "credential");
        using var input = new SecretValue(text);
        var payload = protector.Protect(instance, secret, key, input);
        var second = protector.Protect(instance, secret, key, input);
        using var owner = WindowsIdentity.GetCurrent();
        Assert.Equal("windows-user-dpapi-utf8-v1", payload.ProtectionScheme);
        Assert.Equal(owner.User!.Value, payload.OwnerSid);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(payload.Ciphertext.Span)), payload.Sha256);
        Assert.False(payload.Ciphertext.Span.SequenceEqual(second.Ciphertext.Span));
        Assert.True(payload.Ciphertext.Span.IndexOf(Encoding.UTF8.GetBytes(text)) < 0);
        var before = payload.Ciphertext.ToArray();
        using var recovered = protector.Unprotect(instance, secret, key, payload);
        recovered.Use(value => Assert.True(value.SequenceEqual(text)));
        Assert.Equal(before, payload.Ciphertext.ToArray());
    }

    [Theory(DisplayName = "Secret Protection Cannot Use An Empty Instance Or Secret Identity")]
    [InlineData(false)]
    [InlineData(true)]
    public void RequiresSecretIdentity(bool emptyInstance)
    {
        using var input = new SecretValue("fixture-only-token");
        Assert.Throws<ArgumentException>(() => new UserSecretProtector().Protect(
            emptyInstance ? Guid.Empty : Guid.NewGuid(), emptyInstance ? Guid.NewGuid() : Guid.Empty,
            new SecretFieldKey("fixture-extension", Guid.NewGuid(), "credential"), input));
    }
}
