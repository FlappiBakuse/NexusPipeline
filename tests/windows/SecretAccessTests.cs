using System.Security.AccessControl;
using System.Security.Principal;
using NexusPipeline.Core.Secrets;
using Xunit;

namespace NexusPipeline.WindowsTests;

public sealed class SecretAccessTests
{
    [Fact(DisplayName = "Credential identity uses the protected state database key")]
    public void ProtectsCredentialIdentity()
    {
        using var fixture = SecretTestRuntime.Create();
        using var connection = NexusPipeline.Platform.Storage.Sqlite.DatabaseConnections.Open(fixture.Database.DatabasePath, readOnly: true, allowPooling: true);
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT ciphertext FROM main.secret_credential_key WHERE singleton=1;";
        Assert.InRange(Assert.IsType<byte[]>(query.ExecuteScalar()).Length, 33, 4096);
        Assert.False(Directory.Exists(Path.Combine(fixture.Instance.RuntimeRoot, "secrets/keys")));
    }

    [Fact(DisplayName = "Fresh Secret Directories And Ciphertext Only Grant The Current User And System Through The Private Acl")]
    public async Task RestrictsPayloadAcls()
    {
        using var fixture = SecretTestRuntime.Create();
        using var value = new SecretValue("private-acl-fixture");
        await fixture.Service.ApplyAsync(Guid.NewGuid(), fixture.Key, 0, SecretDisposition.Set, value, default);
        using var identity = WindowsIdentity.GetCurrent();
        var expected = new[] { identity.User!.Value, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null).Value }.ToHashSet(StringComparer.Ordinal);
        var root = Path.Combine(fixture.Instance.RuntimeRoot, "secrets");
        var security = new DirectoryInfo(root).GetAccessControl(AccessControlSections.Access);
        Assert.True(security.AreAccessRulesProtected);
        Verify(security.GetAccessRules(true, true, typeof(SecurityIdentifier)));
        foreach (var path in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
            Verify(new FileInfo(path).GetAccessControl(AccessControlSections.Access).GetAccessRules(true, true, typeof(SecurityIdentifier)));
        using var plaintext = await fixture.Service.ReadAsync(fixture.Key, default);
        plaintext.Use(chars => Assert.True(chars.SequenceEqual("private-acl-fixture")));

        void Verify(AuthorizationRuleCollection rules)
        {
            var allowed = rules.Cast<FileSystemAccessRule>().Where(rule => rule.AccessControlType == AccessControlType.Allow).ToArray();
            Assert.True(allowed.Select(rule => rule.IdentityReference.Value).ToHashSet(StringComparer.Ordinal).SetEquals(expected));
            Assert.All(allowed, rule => Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights));
        }
    }
}
