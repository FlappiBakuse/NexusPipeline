using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Security;

[SupportedOSPlatform("windows")]
internal static class CredentialIdentity
{
    internal static void Initialize(RuntimeInstance instance, SqliteConnection connection, SqliteTransaction transaction)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            var ciphertext = WindowsDataProtection.Transform(key, Entropy(instance.InstanceId), protect: true, maximumOutputBytes: 1048576);
            using var insert = DatabaseConnections.Command(connection, transaction,
                "INSERT INTO secret_credential_key VALUES(1,$0);", ciphertext);
            insert.ExecuteNonQuery();
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static string Compute(RuntimeInstance instance, SqliteConnection connection, OperationIdentity operation, SecretValue value)
        => Hash(instance, connection, $"nexus.credential.operation/1/{operation.OperationId:D}/{operation.SubjectId}/{operation.RequestDigest}/", value);

    internal static string Identity(RuntimeInstance instance, SqliteConnection connection, SecretFieldKey key, string version, SecretValue value)
    {
        key.RequireExtensionOwner(key.ExtensionId ?? throw new ArgumentException("work_identity_owner_invalid"));
        if (version is not { Length: >= 1 and <= 32 } || version.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
            throw new ArgumentException("work_identity_version_invalid");
        return Hash(instance, connection, $"nexus.work.credential-identity/1/{key.ExtensionId}/{key.Field}/{version}/", value);
    }

    private static string Hash(RuntimeInstance instance, SqliteConnection connection, string domain, SecretValue value)
    {
        using var query = DatabaseConnections.Command(connection, null, """
            SELECT k.ciphertext FROM main.secret_credential_key k CROSS JOIN main.state_identity i
            WHERE k.singleton=1 AND i.singleton=1 AND i.instance_id=$0;
            """, instance.InstanceId.ToString("D"));
        if (query.ExecuteScalar() is not byte[] { Length: >= 1 and <= 4096 } ciphertext)
            throw new IOException("credential_identity_unavailable");
        byte[] key;
        try { key = WindowsDataProtection.Transform(ciphertext, Entropy(instance.InstanceId), protect: false, maximumOutputBytes: 1048576); }
        catch (CryptographicException error) { throw new IOException("credential_identity_unverified", error); }
        try
        {
            if (key.Length != 32) throw new IOException("credential_identity_unverified");
            using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
            hash.AppendData(Encoding.UTF8.GetBytes(domain));
            value.Use(chars => hash.AppendData(MemoryMarshal.AsBytes(chars)));
            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static bool Matches(string? expected, string? actual) => expected is null ? actual is null :
        actual is not null && expected.Length == 64 && actual.Length == 64 &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(actual));

    private static byte[] Entropy(Guid instanceId) => Encoding.UTF8.GetBytes($"nexus.credential-identity/1/{instanceId:D}");
}
