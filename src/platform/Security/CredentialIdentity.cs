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
    internal static void Initialize(RuntimeInstance instance)
    {
        var path = KeyPath(instance);
        if (File.Exists(path)) { Verify(instance); return; }
        WindowsSecretDirectory.Initialize(instance);
        var key = RandomNumberGenerator.GetBytes(32);
        try { AtomicFile.Write(instance.RuntimeRoot, path, WindowsDataProtection.Transform(key, Entropy(instance.InstanceId), true, 4096)); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static void Verify(RuntimeInstance instance) => CryptographicOperations.ZeroMemory(ReadKey(instance));

    private static byte[] ReadKey(RuntimeInstance instance)
    {
        using var stream = new FileStream(KeyPath(instance), FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length is < 1 or > 4096) throw new IOException("credential_identity_unavailable");
        var ciphertext = new byte[stream.Length];
        stream.ReadExactly(ciphertext);
        var key = WindowsDataProtection.Transform(ciphertext, Entropy(instance.InstanceId), false, 32);
        if (key.Length == 32) return key;
        CryptographicOperations.ZeroMemory(key);
        throw new IOException("credential_identity_unverified");
    }

    private static string KeyPath(RuntimeInstance instance) => PathGuard.Resolve(instance.RuntimeRoot, "secrets/credential-key.dpapi");

    internal static string Compute(RuntimeInstance instance, SqliteConnection connection, OperationIdentity operation, SecretValue value, SqliteTransaction? transaction = null)
        => Hash(instance, connection, $"nexus.credential.operation/1/{operation.OperationId:D}/{operation.SubjectId}/{operation.RequestDigest}/", value, transaction);

    internal static string Identity(RuntimeInstance instance, SqliteConnection connection, SecretFieldKey key, string version, SecretValue value)
    {
        key.RequireExtensionOwner(key.ExtensionId ?? throw new ArgumentException("work_identity_owner_invalid"));
        if (version is not { Length: >= 1 and <= 32 } || version.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
            throw new ArgumentException("work_identity_version_invalid");
        return Hash(instance, connection, $"nexus.work.credential-identity/1/{key.ExtensionId}/{key.Field}/{version}/", value);
    }

    private static string Hash(RuntimeInstance instance, SqliteConnection connection, string domain, SecretValue value, SqliteTransaction? transaction = null)
    {
        using var query = DatabaseConnections.Command(connection, transaction,
            "SELECT instance_id FROM main.state_identity WHERE singleton=1;");
        if (query.ExecuteScalar() is not string id || id != instance.InstanceId.ToString("D"))
            throw new IOException("credential_identity_unavailable");
        var key = ReadKey(instance);
        try
        {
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
