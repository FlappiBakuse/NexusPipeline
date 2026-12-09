using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Security;

[SupportedOSPlatform("windows")]
public sealed class SecretFieldStore : ISecretFieldStore
{
    private readonly NexusStateDatabase _database;
    private readonly RuntimeInstance _instance;
    private readonly SecretPayloadFiles _files;
    private readonly SecretOperationFlights _flights = new();
    private readonly ISecretPreparationObserver? _observer;
    private sealed record MutationReceipt(string Kind, long Revision, Guid? SecretId, bool Readable, string? Proof);

    public SecretFieldStore(RuntimeInstance instance, NexusStateDatabase database, ISecretPreparationObserver? observer)
    {
        if (instance.InstanceId != database.InstanceId || !string.Equals(database.DatabasePath,
            DatabaseLayout.RuntimePath(instance), StringComparison.OrdinalIgnoreCase))
            throw new IOException("secret_store_instance_unbound");
        _instance = instance;
        _database = database;
        _files = new(instance, new());
        _observer = observer;
    }

    public ValueTask<SecretFieldStatus> GetStateAsync(SecretFieldKey key, CancellationToken cancellationToken)
    {
        RequireInstanceKey(key);
        cancellationToken.ThrowIfCancellationRequested();
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        return ValueTask.FromResult(Status(key, SecretFieldRows.ReadField(connection, null, key), connection, null, null));
    }

    internal Dictionary<NotificationSecretField, SecretFieldStatus> ReadNotificationStates(Guid taskId,
        Func<NotificationSecretField, List<IDisposable>?>? heldForField, Action? requireAccess)
    {
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var fields = SecretFieldRows.ReadNotificationFields(connection, transaction, _instance.InstanceId, taskId);
        var statuses = new Dictionary<NotificationSecretField, SecretFieldStatus>();
        foreach (var field in Enum.GetValues<NotificationSecretField>())
        {
            requireAccess?.Invoke();
            var key = SecretFieldKey.NotificationTask(_instance.InstanceId, taskId, field);
            statuses.Add(field, Status(key, fields.GetValueOrDefault(field) ?? new(0, null), connection, transaction, heldForField?.Invoke(field)));
        }
        transaction.Commit();
        return statuses;
    }

    public ValueTask<SecretValue> ReadAsync(SecretFieldKey key, CancellationToken cancellationToken)
        => ValueTask.FromResult(ReadVersioned(key, cancellationToken, allowUnavailable: false).Content!);

    public ValueTask<(SecretValue? Content, Guid? SecretId, long Revision)> ReadVersionedAsync(
        SecretFieldKey key, CancellationToken cancellationToken) =>
        ValueTask.FromResult(ReadVersioned(key, cancellationToken, allowUnavailable: true));

    private (SecretValue? Content, Guid? SecretId, long Revision) ReadVersioned(
        SecretFieldKey key, CancellationToken cancellationToken, bool allowUnavailable)
    {
        RequireInstanceKey(key);
        key.RequireGenericRead();
        cancellationToken.ThrowIfCancellationRequested();
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var state = SecretFieldRows.ReadField(connection, transaction, key);
        if (state.SecretId is not { } id)
        {
            if (!allowUnavailable) throw new IOException("secret_not_configured");
            return (null, null, state.Revision);
        }
        SecretValue? value = null;
        try { value = _files.Read(id, key); }
        catch (Exception error) when (allowUnavailable &&
            error is IOException or CryptographicException or Win32Exception or UnauthorizedAccessException) { }
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
            return (value, id, state.Revision);
        }
        catch { value?.Dispose(); throw; }
    }

    internal SecretValue ReadHostProxy(SecretFieldReference expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var key = SecretFieldKey.HostProxyPassword(_instance.InstanceId);
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        SecretFieldRows.RequireReference(connection, null, key, expected);
        if (expected.SecretId is not { } id) throw new IOException("secret_not_configured");
        return _files.Read(id, key);
    }

    internal SecretValue ReadNotificationSnapshot(Guid task, NotificationSecretField field, Guid id) =>
        _files.Read(id, SecretFieldKey.NotificationTask(_instance.InstanceId, task, field));

    internal SecretValue ReadProjectInput(SecretFieldKey key, SecretFieldReference expected)
    {
        RequireInstanceKey(key); key.RequireExtensionOwner(key.ExtensionId!);
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        SecretFieldRows.RequireReference(connection, null, key, expected);
        if (expected.SecretId is not { } id) throw new IOException("secret_not_configured");
        return _files.Read(id, key);
    }

    internal SecretValue ReadControlBearer(SecretFieldReference expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var key = SecretFieldKey.HostControlBearer(_instance.InstanceId);
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        SecretFieldRows.RequireReference(connection, null, key, expected);
        if (expected.SecretId is not { } id) throw new IOException("secret_not_configured");
        return _files.Read(id, key);
    }

    internal static SecretValue? ReadArchivedControlBearer(RuntimeInstance archive, SqliteConnection connection)
    {
        var key = SecretFieldKey.HostControlBearer(archive.InstanceId);
        var reference = SecretFieldRows.ReadField(connection, null, key);
        return reference.SecretId is { } id ? new SecretPayloadFiles(archive, new()).Read(id, key) : null;
    }

    internal SecretPayloadLease HoldControlBearer(SecretFieldReference expected)
    {
        var key = SecretFieldKey.HostControlBearer(_instance.InstanceId);
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        SecretFieldRows.RequireReference(connection, null, key, expected);
        if (expected.SecretId is not { } id) throw new IOException("secret_not_configured");
        return _files.Hold(id);
    }

    public async ValueTask<SecretFieldStatus> ApplyAsync(Guid operationId, SecretFieldKey key, long expectedRevision,
        SecretDisposition disposition, SecretValue? value, CancellationToken cancellationToken)
    {
        using var flight = await ReserveOperationAsync(operationId, cancellationToken).ConfigureAwait(false);
        return await ApplyReservedAsync(flight, operationId, key, expectedRevision, disposition, value, cancellationToken).ConfigureAwait(false);
    }

    internal ValueTask<SecretOperationFlights.Lease> ReserveOperationAsync(Guid operationId, CancellationToken cancellationToken)
    {
        if (operationId == Guid.Empty) throw new ArgumentException("secret_mutation_invalid");
        return _flights.EnterAsync(operationId, cancellationToken);
    }

    internal ValueTask<SecretFieldStatus> ApplyReservedAsync(SecretOperationFlights.Lease reservation, Guid operationId, SecretFieldKey key,
        long expectedRevision, SecretDisposition disposition, SecretValue? value, CancellationToken cancellationToken)
    {
        reservation.Require(_flights, operationId);
        return ApplyCore(operationId, key, expectedRevision, disposition, value, cancellationToken);
    }

    private ValueTask<SecretFieldStatus> ApplyCore(Guid operationId, SecretFieldKey key, long expectedRevision,
        SecretDisposition disposition, SecretValue? value, CancellationToken cancellationToken)
    {
        RequireInstanceKey(key);
        key.RequireStandaloneMutation();
        if (operationId == Guid.Empty || expectedRevision is < 0 or > SecretFieldReference.MaximumRevision || !Enum.IsDefined(disposition)
            || (disposition == SecretDisposition.Set) != (value is not null)) throw new ArgumentException("secret_mutation_invalid");
        cancellationToken.ThrowIfCancellationRequested();
        var identity = Identity(operationId, key, expectedRevision, disposition);
        string? proof;
        using (var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true))
        {
            proof = value is null ? null : CredentialIdentity.Compute(_instance, connection, identity, value);
            var replay = ReadReplay(connection, null, identity, proof);
            if (replay is not null) return ValueTask.FromResult(replay);
        }
        var prior = GetStateAsync(key, cancellationToken).GetAwaiter().GetResult();
        if (prior.Revision != expectedRevision) throw new InvalidOperationException("secret_revision_conflict");
        SecretPayloadLease? staged = null;
        try
        {
            if (value is not null)
            {
                staged = _files.WriteCandidate(key, value);
                _observer?.Reached(SecretPreparationPoint.CiphertextFlushed, operationId);
            }
            var result = _database.Write((connection, transaction) =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!OperationRows.Accept(connection, transaction, identity, DateTimeOffset.UtcNow).IsNew)
                    return (State: ReadReplay(connection, transaction, identity, proof) ?? throw new IOException("secret_operation_result_missing"), IsNew: false);
                var before = SecretFieldRows.ReadField(connection, transaction, key);
                if (before != new SecretFieldReference(prior.Revision, prior.SecretId))
                    throw new InvalidOperationException("secret_revision_conflict");
                var candidate = staged?.Identity;
                var next = SecretMutationPolicy.Apply(before, expectedRevision, disposition, candidate?.SecretId);
                var readable = disposition == SecretDisposition.Set || disposition == SecretDisposition.Keep && prior.IsReadable;
                WriteResult(connection, transaction, identity, key, next, candidate, readable, proof);
                return (State: new SecretFieldStatus(next.Revision, next.SecretId, next.SecretId is not null, readable), IsNew: true);
            }, durable: true);
            if (result.IsNew && disposition != SecretDisposition.Keep) _files.Reclaim(_database, prior.SecretId);
            if (result.IsNew && staged is not null) _observer?.Reached(SecretPreparationPoint.Published, operationId);
            return ValueTask.FromResult(result.State);
        }
        finally
        {
            staged?.Dispose();
            if (staged is not null) _files.Reclaim(_database, staged.Identity.SecretId);
        }
    }

    internal SecretFieldStatus? Lookup(Guid operationId, SecretFieldKey key, long expectedRevision,
        SecretDisposition disposition, SecretValue? value, CancellationToken cancellationToken)
    {
        RequireInstanceKey(key);
        key.RequireStandaloneMutation();
        if (operationId == Guid.Empty || expectedRevision is < 0 or > SecretFieldReference.MaximumRevision || !Enum.IsDefined(disposition)
            || (disposition == SecretDisposition.Set) != (value is not null)) throw new ArgumentException("secret_mutation_invalid");
        cancellationToken.ThrowIfCancellationRequested();
        var identity = Identity(operationId, key, expectedRevision, disposition);
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        var proof = value is null ? null : CredentialIdentity.Compute(_instance, connection, identity, value);
        return ReadReplay(connection, null, identity, proof);
    }

    private SecretFieldStatus Status(SecretFieldKey key, SecretFieldReference state, SqliteConnection connection, SqliteTransaction? transaction,
        List<IDisposable>? held)
    {
        if (state.SecretId is not { } id) return new(state.Revision, null, false, false);
        try
        {
            if (held is null) { using var material = _files.Read(id, key); }
            else held.Add(_files.HoldReadable(ReadPayload(connection, transaction, id, false), key));
            return new(state.Revision, id, true, true);
        }
        catch (Exception error) when (error is IOException or CryptographicException or Win32Exception or UnauthorizedAccessException)
        { return new(state.Revision, id, true, false); }
    }

    public static OperationIdentity Identity(Guid id, SecretFieldKey key, long revision, SecretDisposition disposition) =>
        SecretFieldOperation.Identity(id, key, revision, disposition);

    internal static SecretFieldStatus? ReadReplay(SqliteConnection connection, SqliteTransaction? transaction, OperationIdentity identity, string? proof)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT m.subject,m.request_digest,m.receipt_json FROM main.operation_deduplication m WHERE m.operation_id=$id;
            """;
        command.Parameters.AddWithValue("$id", identity.OperationId.ToString("D"));
        using var reader = command.ExecuteReader();
        if (!reader.Read())
        {
            reader.Close();
            if (OperationRows.ReadExisting(connection, transaction, identity) is not null)
                throw new IOException("secret_operation_result_missing");
            return null;
        }
        if (reader.GetString(0) != identity.SubjectId || reader.GetString(1) != identity.RequestDigest || identity.Kind != "secret.change")
            throw new OperationConflictException();
        var receipt = reader.IsDBNull(2) ? null : JsonSerializer.Deserialize<MutationReceipt>(reader.GetString(2), RuntimeDocumentFile.Json);
        if (receipt is null || receipt.Revision < 0 || receipt.SecretId == Guid.Empty || receipt.Readable && receipt.SecretId is null)
            throw new IOException("secret_operation_result_missing");
        if (receipt.Kind != identity.Kind || !CredentialIdentity.Matches(receipt.Proof, proof)) throw new OperationConflictException();
        return new(receipt.Revision, receipt.SecretId, receipt.SecretId is not null, receipt.Readable);
    }

    internal static SecretPayloadIdentity ReadPayload(SqliteConnection connection, SqliteTransaction? transaction, Guid id, bool allowRetired)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT protection_scheme,owner_sid,digest,size_bytes,state FROM main.secret_payloads WHERE secret_id=$id;";
        command.Parameters.AddWithValue("$id", id.ToString("D"));
        using var reader = command.ExecuteReader();
        if (!reader.Read() || reader.GetString(4) != "committed" && !(allowRetired && reader.GetString(4) == "retired")) throw new IOException("secret_payload_reference_unverified");
        return new(id, reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt64(3));
    }

    internal static void WriteResult(SqliteConnection connection, SqliteTransaction transaction, OperationIdentity operation, SecretFieldKey key,
        SecretFieldReference next, SecretPayloadIdentity? candidate, bool readable, string? proof)
    {
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        if (candidate is not null && key.OwnerKind == FieldOwnerKind.NotificationTask)
        {
            command.CommandText = "UPDATE main.secret_payloads SET state='committed' WHERE secret_id=$secret AND state='prepared';";
            command.Parameters.AddWithValue("$secret", candidate.SecretId.ToString("D"));
            if (command.ExecuteNonQuery() != 1) throw new IOException("secret_candidate_state_changed");
            command.Parameters.Clear();
        }
        SecretFieldRows.RequireDatabaseKey(connection, transaction, key);
        command.CommandText = "INSERT INTO main.secrets(owner_kind,owner_id,subject_id,field,revision,secret_id,updated_at) VALUES($kind,$owner,$subject,$field,$revision,$secret,$updated) " +
            "ON CONFLICT(owner_kind,owner_id,subject_id,field) DO UPDATE SET revision=excluded.revision,secret_id=excluded.secret_id,updated_at=excluded.updated_at;";
        SecretFieldRows.BindKey(command, key);
        command.Parameters.AddWithValue("$revision", next.Revision);
        command.Parameters.AddWithValue("$secret", next.SecretId is { } secret ? secret.ToString("D") : DBNull.Value);
        command.Parameters.AddWithValue("$updated", DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
        command.Parameters.Clear();
        command.CommandText = """
            INSERT INTO main.operation_deduplication(subject,operation_id,request_digest,receipt_json)
            SELECT subject_id,operation_id,request_digest,$receipt FROM main.operations
            WHERE operation_id=$operation AND subject_id=$subject AND request_digest=$digest
                AND operation_kind=$kind AND status='accepted';
            """;
        command.Parameters.AddWithValue("$operation", operation.OperationId.ToString("D"));
        command.Parameters.AddWithValue("$subject", operation.SubjectId);
        command.Parameters.AddWithValue("$digest", operation.RequestDigest);
        command.Parameters.AddWithValue("$kind", operation.Kind);
        var receipt = JsonSerializer.Serialize(new MutationReceipt(operation.Kind, next.Revision, next.SecretId, readable, proof), RuntimeDocumentFile.Json);
        command.Parameters.AddWithValue("$receipt", receipt);
        if (command.ExecuteNonQuery() != 1) throw new IOException("secret_operation_result_missing");
        command.CommandText = "UPDATE main.operations SET status='completed' WHERE operation_id=$operation;";
        command.ExecuteNonQuery();
    }

    internal static SecretPayloadIdentity RegisterCandidate(SqliteConnection connection, SqliteTransaction transaction, Guid operation,
        Guid? expectedSecretId, SecretPayloadLease staged)
    {
        staged.RequireCurrent();
        var candidate = staged.Identity;
        if (candidate.SecretId != expectedSecretId) throw new IOException("secret_candidate_identity_changed");
        using var command = DatabaseConnections.Command(connection, transaction,
            "INSERT INTO main.secret_payloads VALUES($0,$1,$2,$3,$4,$5,'prepared');", candidate.SecretId.ToString("D"),
            operation.ToString("D"), candidate.Scheme, candidate.OwnerSid, candidate.Digest, candidate.SizeBytes);
        command.ExecuteNonQuery();
        return candidate;
    }

    public static void VerifyInventory(NexusStateDatabase database)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT owner_kind,owner_id,subject_id,field,revision,secret_id FROM main.secrets;";
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var kind = rows.GetString(0) switch
            {
                "extension" => FieldOwnerKind.Extension, "host" => FieldOwnerKind.Host,
                "notificationTask" => FieldOwnerKind.NotificationTask,
                _ => throw new IOException("secret_field_owner_invalid")
            };
            var subject = Guid.ParseExact(rows.GetString(2), "D");
            if (rows.GetString(2) != subject.ToString("D")) throw new IOException("secret_field_identity_invalid");
            Guid? ownerInstance = kind == FieldOwnerKind.NotificationTask ? Guid.ParseExact(rows.GetString(1), "D") : null;
            try
            {
                _ = new SecretFieldKey(kind, kind == FieldOwnerKind.Extension ? rows.GetString(1) : null, subject, rows.GetString(3), ownerInstance);
            }
            catch (ArgumentException error)
            {
                throw new IOException("secret_field_owner_invalid", error);
            }
            if (kind == FieldOwnerKind.NotificationTask)
            {
                if (rows.GetString(1) != database.InstanceId.ToString("D")) throw new IOException("secret_notification_instance_unbound");
            }
            if (kind == FieldOwnerKind.Host && (rows.GetString(1) != subject.ToString("D") || subject != database.InstanceId))
                throw new IOException("secret_host_instance_unbound");
            _ = new SecretFieldReference(rows.GetInt64(4), rows.IsDBNull(5) ? null : Guid.ParseExact(rows.GetString(5), "D"));
            if (!rows.IsDBNull(5) && rows.GetString(5) != Guid.ParseExact(rows.GetString(5), "D").ToString("D"))
                throw new IOException("secret_payload_reference_unverified");
        }
    }

    internal static void VerifyFiles(RuntimeInstance instance, SqliteConnection connection, SqliteTransaction? transaction = null)
    {
        CredentialIdentity.Verify(instance);
        var files = new SecretPayloadFiles(instance, new());
        using var query = DatabaseConnections.Command(connection, transaction,
            "SELECT owner_kind,owner_id,subject_id,field,secret_id FROM main.secrets WHERE secret_id IS NOT NULL;");
        using var rows = query.ExecuteReader();
        while (rows.Read())
        {
            var subject = Guid.ParseExact(rows.GetString(2), "D");
            var field = rows.GetString(3);
            var key = rows.GetString(0) switch
            {
                "host" when subject == instance.InstanceId => new SecretFieldKey(FieldOwnerKind.Host, null, subject, field, null),
                "extension" => new SecretFieldKey(rows.GetString(1), subject, field),
                "notificationTask" when rows.GetString(1) == instance.InstanceId.ToString("D") =>
                    SecretFieldKey.NotificationTask(instance.InstanceId, subject, NotificationSecretFields.Parse(field)),
                _ => throw new IOException("secret_field_owner_invalid")
            };
            using var value = files.Read(Guid.ParseExact(rows.GetString(4), "D"), key);
        }
    }

    private void RequireInstanceKey(SecretFieldKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (key.OwnerKind == FieldOwnerKind.Host && key.SubjectId != _instance.InstanceId)
            throw new IOException("secret_host_instance_unbound");
        if (key.OwnerKind == FieldOwnerKind.NotificationTask && key.OwnerInstanceId != _instance.InstanceId)
            throw new IOException("secret_notification_instance_unbound");
    }

}


