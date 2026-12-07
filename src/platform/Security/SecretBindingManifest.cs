using System.Runtime.CompilerServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Security;

[SupportedOSPlatform("windows")]
internal sealed class SecretBindingManifest(RuntimeInstance instance)
{
    private const int MaximumBytes = 16 * 1024 * 1024;
    private static readonly ConditionalWeakTable<SqliteTransaction, List<Binding>> Changes = new();
    private readonly byte[] _entropy = Encoding.UTF8.GetBytes($"nexus.secret-bindings/1/{instance.InstanceId:D}");
    private readonly SecretPayloadFiles _files = new(instance, new());
    private string PathFor(string file) => PhysicalPathPolicy.NormalizeWithoutLinks(Path.Combine(instance.RuntimeRoot, "secrets", file));
    private string Published => PathFor("bindings.json");
    private string Pending => PathFor(".bindings-pending.json");
    private sealed record Binding(SecretFieldKey Key, long Revision, SecretPayloadIdentity? Payload, OperationIdentity Operation, string Receipt);
    private sealed record Inventory(Guid InstanceId, Guid PublicationId, byte[] CredentialKey, Binding[] Fields);
    private sealed record SealedInventory(Inventory Inventory, byte[] Seal);

    internal void VerifyCurrent(SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        if (File.Exists(Pending)) throw new IOException("debug_secret_publication_pending");
        var inventory = Read(Published);
        if (Decision(connection, transaction) != inventory?.PublicationId.ToString("D"))
            throw new IOException("debug_secret_binding_mismatch");
        if (inventory is null) return;
        foreach (var binding in inventory.Fields)
        {
            if (binding.Payload is not { } payload) continue;
            using var held = _files.HoldReadable(payload, binding.Key);
        }
    }

    internal static bool HasChanges(SqliteTransaction transaction) => Changes.TryGetValue(transaction, out _);

    internal static void Stage(SqliteConnection connection, SqliteTransaction transaction, OperationIdentity operation,
        SecretFieldKey key, SecretFieldReference next, string receipt)
    {
        var payload = next.SecretId is { } id ? SecretFieldStore.ReadPayload(connection, transaction, id, false) : null;
        Changes.GetOrCreateValue(transaction).Add(new(key, next.Revision, payload, operation, receipt));
    }

    internal void Commit(SqliteConnection connection, SqliteTransaction transaction, Action commit)
    {
        if (!Changes.TryGetValue(transaction, out var changes)) { commit(); return; }
        ResolvePending(connection, preserveUnresolved: true, transaction);
        var published = Read(Published);
        var wasReconciled = published is null || Decision(connection, transaction) == published.PublicationId.ToString("D");
        var fields = published?.Fields.ToDictionary(item => item.Key) ?? [];
        foreach (var change in changes) fields[change.Key] = change;
        using var readKey = DatabaseConnections.Command(connection, transaction, "SELECT ciphertext FROM secret_credential_key WHERE singleton=1;");
        var key = readKey.ExecuteScalar() as byte[] ?? throw new IOException("credential_identity_unavailable");
        var next = new Inventory(instance.InstanceId, Guid.NewGuid(), key, fields.Values.ToArray());
        var seal = WindowsDataProtection.Transform(Digest(next), _entropy, protect: true, maximumOutputBytes: 1048576);
        var bytes = RuntimeDocumentFile.Encode(new SealedInventory(next, seal));
        if (bytes.Length > MaximumBytes) throw new IOException("secret_binding_manifest_too_large");
        RuntimeDocumentFile.Replace(Pending, bytes, durable: true);
        if (wasReconciled) SetDecision(connection, transaction, next.PublicationId);
        commit();
        File.Move(Pending, Published, overwrite: true);
    }

    private void ResolvePending(SqliteConnection connection, bool preserveUnresolved, SqliteTransaction? transaction)
    {
        if (Read(Pending) is not { } pending) return;
        if (Decision(connection, transaction) == pending.PublicationId.ToString("D"))
            File.Move(Pending, Published, overwrite: true);
        else if (!preserveUnresolved) File.Delete(Pending);
    }

    internal void Reconcile(NexusStateDatabase database, Action<string, string>? failed)
    {
        Inventory? inventory;
        using (var connection = database.Open())
        {
            ResolvePending(connection, preserveUnresolved: database.Recovery.Reason is not null, transaction: null);
            inventory = Read(Published);
            if (inventory is null || Decision(connection, null) == inventory.PublicationId.ToString("D")) return;
        }
        database.Write((writer, transaction) =>
        {
            DatabaseConnections.Execute(writer, transaction,
                "UPDATE secret_credential_key SET ciphertext=$0 WHERE singleton=1;", inventory.CredentialKey);
            return 0;
        }, durable: true);
        var allSucceeded = true;
        foreach (var binding in inventory.Fields)
        {
            try
            {
                database.Write((writer, transaction) =>
                {
                    Restore(writer, transaction, binding);
                    return 0;
                }, durable: true);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
            {
                allSucceeded = false;
                var target = binding.Payload is { } payload ? $"secrets/payloads/{payload.SecretId:D}" : "secrets/bindings.json";
                var code = binding.Key.OwnerKind == FieldOwnerKind.NotificationTask
                    ? "secret_binding_manifest_unverified" : "secret_binding_payload_unverified";
                failed?.Invoke(target, code);
            }
        }
        if (allSucceeded)
        {
            database.Write((writer, transaction) =>
            {
                SetDecision(writer, transaction, inventory.PublicationId);
                return 0;
            }, durable: true);
        }
    }

    private void Restore(SqliteConnection connection, SqliteTransaction transaction, Binding binding)
    {
        var key = binding.Key;
        var prior = SecretFieldRows.ReadField(connection, transaction, key);
        if (prior.Revision > binding.Revision) return;
        if (prior.Revision == binding.Revision && prior.SecretId == binding.Payload?.SecretId) return;
        if (binding.Payload is { } payload)
        {
            using var held = _files.HoldReadable(payload, key);
            DatabaseConnections.Execute(connection, transaction, """
                INSERT INTO secret_payloads VALUES($0,$1,$2,$3,$4,$5,'committed')
                ON CONFLICT(secret_id) DO UPDATE SET state='committed';
                """, payload.SecretId.ToString("D"), binding.Operation.OperationId.ToString("D"), payload.Scheme,
                payload.OwnerSid, payload.Digest, payload.SizeBytes);
        }
        var secret = (object?)binding.Payload?.SecretId.ToString("D") ?? DBNull.Value;
        using var command = DatabaseConnections.Command(connection, transaction, """
            INSERT INTO secret_fields VALUES($kind,$owner,$subject,$field,$revision,$secret)
            ON CONFLICT(owner_kind,owner_id,subject_id,field) DO UPDATE SET revision=excluded.revision,secret_id=excluded.secret_id;
            """);
        SecretFieldRows.BindKey(command, key);
        command.Parameters.AddWithValue("$revision", binding.Revision);
        command.Parameters.AddWithValue("$secret", secret);
        command.ExecuteNonQuery();
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO operation_deduplication VALUES($0,$1,$2,$3) ON CONFLICT(operation_id) DO NOTHING;
            """, binding.Operation.SubjectId, binding.Operation.OperationId.ToString("D"), binding.Operation.RequestDigest, binding.Receipt);
    }

    private Inventory? Read(string path)
    {
        if (!File.Exists(path)) return null;
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (input.Length is < 1 or > MaximumBytes) throw Invalid();
        var envelope = JsonSerializer.Deserialize<SealedInventory>(input, RuntimeDocumentFile.Json) ?? throw Invalid();
        var inventory = envelope.Inventory;
        if (inventory is null || inventory.InstanceId != instance.InstanceId || inventory.PublicationId == Guid.Empty ||
            inventory.CredentialKey is not { Length: >= 1 and <= 4096 } || inventory.Fields is null ||
            envelope.Seal is not { Length: >= 1 and <= 4096 })
            throw Invalid();
        var digest = WindowsDataProtection.Transform(envelope.Seal, _entropy, protect: false, maximumOutputBytes: 32);
        if (!CryptographicOperations.FixedTimeEquals(Digest(inventory), digest)) throw Invalid();
        return inventory;
    }

    private static byte[] Digest(Inventory inventory) => SHA256.HashData(RuntimeDocumentFile.Encode(inventory));
    private static string? Decision(SqliteConnection connection, SqliteTransaction? transaction)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT publication_id FROM secret_binding_publication WHERE singleton=1;");
        return command.ExecuteScalar() as string;
    }
    private static void SetDecision(SqliteConnection connection, SqliteTransaction transaction, Guid id) =>
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO secret_binding_publication VALUES(1,$0)
            ON CONFLICT(singleton) DO UPDATE SET publication_id=excluded.publication_id;
            """, id.ToString("D"));
    private static IOException Invalid() => new("secret_binding_manifest_unverified");
}
