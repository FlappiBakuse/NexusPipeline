using System.Security.Cryptography;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.WindowsTests;

public sealed class BearerFreshnessTests
{
    [Theory(DisplayName = "An Already Minted Bearer Rechecks Its Actual Producer Before Every Sensitive Use")]
    [InlineData("subject")]
    [InlineData("operation")]
    [InlineData("revision")]
    public async Task RechecksProducerIdentity(string fault)
    {
        using var fixture = SecretTestRuntime.Create();
        const string token = "control_Actual_Minted_Producer_Proof_032";
        var operation = Guid.NewGuid();
        using var material = new SecretValue(token);
        await fixture.Service.ApplyAsync(operation, SecretFieldKey.HostControlBearer(fixture.Instance.InstanceId),
            0, SecretDisposition.Set, material, default);
        using var verifier = new ControlBearerVerifier(fixture.Instance, fixture.Database, fixture.Lease, fixture.Index, fixture.Service);
        var proof = Assert.IsType<VerifiedControlBearer>(verifier.Verify(token));
        proof.RequireCurrent();
        using (var connection = DatabaseConnections.Open(fixture.Database.DatabasePath, false, true))
        {
            using var query = DatabaseConnections.Command(connection, null, fault switch
            {
                "subject" => "UPDATE main.operations SET subject_id='local:another-owner' WHERE operation_id=$0;",
                "operation" => "UPDATE main.operations SET status='accepted' WHERE operation_id=$0;",
                _ => "UPDATE main.operation_deduplication SET receipt_json=json_set(receipt_json,'$.revision',json_extract(receipt_json,'$.revision')+1) WHERE operation_id=$0;"
            }, operation.ToString("D"));
            Assert.Equal(1, query.ExecuteNonQuery());
        }
        var before = Fingerprints(fixture.Instance.RuntimeRoot);
        Assert.Throws<IOException>(() => proof.RequireCurrent());
        Assert.Equal(before, Fingerprints(fixture.Instance.RuntimeRoot));
    }

    private static string[] Fingerprints(string root) =>
        Directory.EnumerateFiles(Path.Combine(root, "secrets"), "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Select(path => Path.GetRelativePath(root, path) + ":" + Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)))).ToArray();
}
