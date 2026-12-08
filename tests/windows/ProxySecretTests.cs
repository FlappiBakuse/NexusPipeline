using System.Text;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Security;
using Xunit;

namespace NexusPipeline.WindowsTests;

public sealed class ProxySecretTests
{
    private const string Canary = "host-proxy-dpapi-fixture-canary-018";

    [Fact(DisplayName = "Host And Extension Fields Use Distinct Cipher References And Exact Operation Replay")]
    public async Task SeparatesCredentialOwners()
    {
        using var fixture = SecretTestRuntime.Create();
        var host = SecretFieldKey.HostProxyPassword(fixture.Instance.InstanceId);
        var extension = new SecretFieldKey("host", fixture.Instance.InstanceId, "proxy-password");
        using var material = new SecretValue(Canary);
        using var extensionMaterial = new SecretValue("extension-fixture-different-value");
        var operation = Guid.NewGuid();
        var state = await fixture.Service.ApplyAsync(operation, host, 0, SecretDisposition.Set, material, default);
        var other = await fixture.Service.ApplyAsync(Guid.NewGuid(), extension, 0, SecretDisposition.Set, extensionMaterial, default);
        Assert.NotEqual(state.SecretId, other.SecretId);
        await Assert.ThrowsAsync<OperationConflictException>(async () =>
            await fixture.Service.ApplyAsync(operation, extension, 0, SecretDisposition.Set, material, default));
        using (var root = Root(fixture, out var owner))
        using (var credential = fixture.Service.PrepareProxyCredential(root, owner))
        {
            credential.VerifyHeld(fixture.Instance.InstanceId, owner);
            Assert.Equal(new SecretFieldReference(state.Revision, state.SecretId), credential.Reference);
            credential.Use(value => Assert.True(value.SequenceEqual(Canary)));
        }
        await fixture.Service.ApplyAsync(Guid.NewGuid(), host, 1, SecretDisposition.Clear, null, default);
        Assert.Equal(state, await fixture.Service.ApplyAsync(operation, host, 0, SecretDisposition.Set, material, default));
        using var extensionRead = await fixture.Service.ReadAsync(extension, default);
        extensionRead.Use(value => Assert.True(value.SequenceEqual("extension-fixture-different-value")));
        AssertNoPlaintext(fixture);
    }

    private static ResourceOperationLease Root(SecretTestRuntime fixture, out Guid owner)
    {
        owner = Guid.NewGuid();
        return fixture.Resources.TryAcquire(owner, [new("secrets:fields", ResourceClaimMode.Reference)]).Lease
            ?? throw new IOException("fixture_root_unavailable");
    }

    private static void AssertNoPlaintext(SecretTestRuntime fixture)
    {
        foreach (var path in Directory.EnumerateFiles(fixture.Instance.RuntimeRoot, "*", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(path) != "instance.lock" && !path.EndsWith("-shm", StringComparison.Ordinal)))
        {
            using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var contents = new MemoryStream();
            file.CopyTo(contents);
            var bytes = contents.ToArray();
            Assert.True(bytes.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Canary)) < 0);
            Assert.True(bytes.AsSpan().IndexOf(Encoding.Unicode.GetBytes(Canary)) < 0);
        }
    }
}
