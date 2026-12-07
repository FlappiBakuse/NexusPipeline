using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Security;

[SupportedOSPlatform("windows")]
public sealed class ControlBearerVerifier : IDisposable
{
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly InstanceLease _lease;
    private readonly SecretFieldStore _secrets;
    private readonly IRecoveryIndex _recovery;
    private readonly SecretFieldService _service;
    private readonly object _gate = new();
    private LoadedCredential? _loaded;
    private bool _disposed;
    private bool _mutating;
    private readonly AsyncLocal<ControlBearerRequest?> _requests = new();
    private readonly AsyncLocal<ControlPublicationScope?> _publications = new();

    public ControlBearerVerifier(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease, IRecoveryIndex recovery,
        SecretFieldService service)
    {
        lease.VerifyHeld(instance);
        _secrets = new(instance, database, null);
        _instance = instance; _database = database; _lease = lease; _recovery = recovery ?? throw new ArgumentNullException(nameof(recovery));
        _service = service;
        service.BindControlBearer(instance, database, lease, this);
    }

    public VerifiedControlBearer? Verify(ReadOnlySpan<char> presented) => Verify(presented, CancellationToken.None);

    internal VerifiedControlBearer? Verify(ReadOnlySpan<char> presented, CancellationToken cancellation)
    {
        _lease.VerifyHeld(_instance);
        if (!ValidToken(presented)) return null;
        Span<byte> utf8 = stackalloc byte[256];
        var count = Encoding.ASCII.GetBytes(presented, utf8);
        var candidate = SHA256.HashData(utf8[..count]);
        try
        {
            return _lease.PublishExecution<VerifiedControlBearer?>(() =>
            {
                cancellation.ThrowIfCancellationRequested();
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    var key = SecretFieldKey.HostControlBearer(_instance.InstanceId);
                    SecretFieldReference reference;
                    using (var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true))
                        reference = SecretFieldRows.ReadField(connection, null, key);
                    if (reference.SecretId is null) { Invalidate(); return null; }
                    LoadedCredential loaded;
                    try { loaded = Load(reference, null); }
                    catch (IOException error) when (RecoveryBlocked(error)) { throw; }
                    catch { Invalidate(); throw; }
                    if (!CryptographicOperations.FixedTimeEquals(candidate, loaded.Digest)) return null;
                    return new(this, reference);
                }
            }, cancellation);
        }
        finally { CryptographicOperations.ZeroMemory(utf8); CryptographicOperations.ZeroMemory(candidate); }
    }

    internal void RequireCurrent(VerifiedControlBearer credential, SecretFieldReference reference, CancellationToken cancellation)
    {
        void Check()
        {
            cancellation.ThrowIfCancellationRequested();
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _lease.VerifyHeld(_instance);
                try { _ = Load(reference, credential); }
                catch (IOException error) when (RecoveryBlocked(error)) { throw; }
                catch { Invalidate(); throw; }
            }
        }
        if (_publications.Value?.Allows(credential, _requests.Value, _recovery.Current) == true)
        {
            _lease.VerifyHeld(_instance); Check(); return;
        }
        _lease.PublishExecution(Check, cancellation);
    }

    internal IDisposable EnterRequest(VerifiedControlBearer credential, SecretFieldReference reference, CancellationToken cancellation)
    {
        RequireCurrent(credential, reference, cancellation);
        var previous = _requests.Value;
        ControlBearerRequest? request = null;
        request = new(credential, previous, () => { if (ReferenceEquals(_requests.Value, request)) _requests.Value = previous; });
        _requests.Value = request; return request;
    }

    internal ControlPublicationScope? BeginPublication(ResourceOperationLease root, ResourceLeaseManager resources, string extensionId)
    {
        var request = _requests.Value;
        if (request is null) return null;
        var previous = _publications.Value;
        ControlPublicationScope? scope = null;
        scope = _lease.PublishExecution(() =>
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var loaded = Load(request.Credential.Reference, request.Credential);
                var original = _recovery.Current;
                if (!request.IsActive || !original.IsReady || !ReferenceEquals(original, loaded.Recovery))
                    throw new IOException("control_credential_recovery_unverified");
                var held = root.Borrow(resources, root.OperationId,
                    [new("extension-data:" + extensionId, ResourceClaimMode.Mutation), new("secrets:fields", ResourceClaimMode.Mutation)]);
                try
                {
                    return new ControlPublicationScope(request, held, original, () => _recovery.Current,
                        () => { if (ReferenceEquals(_publications.Value, scope)) _publications.Value = previous; });
                }
                catch { held.Dispose(); throw; }
            }
        });
        // The publication queue carries a copied ExecutionContext; activate the scope on its caller.
        _publications.Value = scope; return scope;
    }

    private bool RecoveryBlocked(IOException error) => error.Message == "control_credential_recovery_unverified" && !_recovery.Current.IsReady;

    internal SecretValue ReadLocal()
    {
        return _lease.PublishExecution(() =>
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                var key = SecretFieldKey.HostControlBearer(_instance.InstanceId);
                SecretFieldReference reference;
                using (var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true))
                    reference = SecretFieldRows.ReadField(connection, null, key);
                try { _ = Load(reference, null); return _secrets.ReadControlBearer(reference); }
                catch { Invalidate(); throw; }
            }
        });
    }

    private LoadedCredential Load(SecretFieldReference reference, VerifiedControlBearer? credential)
    {
        if (_mutating) throw new IOException("control_credential_change_pending");
        var generation = _recovery.Current;
        var continuing = !generation.IsReady && credential is not null &&
            _publications.Value?.Allows(credential, _requests.Value, generation) == true;
        if (!generation.IsReady && !continuing) throw new IOException("control_credential_recovery_unverified");
        var producer = RequireProducer(reference);
        if (_loaded is { } current && current.Reference == reference &&
            (ReferenceEquals(generation, current.Recovery) || continuing) && current.Producer == producer)
        { current.Payload.RequireCurrent(); return current; }
        if (continuing) throw new IOException("control_credential_producer_changed");
        RequireRecovery(generation);
        Invalidate();
        SecretPayloadLease? payload = null;
        byte[]? digest = null;
        try
        {
            payload = _secrets.HoldControlBearer(reference);
            using var value = _secrets.ReadControlBearer(reference);
            using (var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true))
                if (!CredentialIdentity.Matches(producer.ReplayProof, CredentialIdentity.Compute(_instance, connection, producer.Operation, value)))
                    throw new IOException("control_credential_producer_unbound");
            value.Use(secret =>
            {
                if (!ValidToken(secret)) throw new IOException("control_credential_value_invalid");
                Span<byte> stored = stackalloc byte[256];
                try
                {
                    var count = Encoding.ASCII.GetBytes(secret, stored);
                    digest = SHA256.HashData(stored[..count]);
                }
                finally { CryptographicOperations.ZeroMemory(stored); }
            });
            if (!ReferenceEquals(generation, _recovery.Current) || RequireProducer(reference) != producer)
                throw new IOException("control_credential_producer_changed");
            payload.RequireCurrent();
            return _loaded = new(reference, producer, generation, digest!, payload);
        }
        catch
        {
            payload?.Dispose();
            if (digest is not null) CryptographicOperations.ZeroMemory(digest);
            throw;
        }
    }

    private void RequireRecovery(RecoveryProjection generation)
    {
        foreach (var group in generation.Isolations.GroupBy(item => item.JournalId))
        {
            if (group.Any(item => item.ReasonCode != "recovery_pending"))
                throw new IOException("control_credential_recovery_unverified");
            // An active journal owned by this Host is a resource hold, not an abandoned or quarantined writer.
            new JournalWriterStore(_database).RequireRegisteredExecutor(group.Key, null);
        }
    }

    private CredentialProducer RequireProducer(SecretFieldReference reference)
    {
        var key = SecretFieldKey.HostControlBearer(_instance.InstanceId);
        if (reference.SecretId is not { } secret || reference.Revision < 1)
            throw new IOException("control_credential_producer_unbound");
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        SecretFieldRows.RequireReference(connection, transaction, key, reference);
        NexusPipeline.Core.Operations.OperationIdentity operation;
        string replayProof;
        using (var query = connection.CreateCommand())
        {
            query.Transaction = transaction;
            query.CommandText = """
                SELECT o.operation_id,o.subject_id,o.request_digest,o.operation_kind,o.status,
                    json_extract(m.receipt_json,'$.revision'),json_extract(m.receipt_json,'$.readable'),json_extract(m.receipt_json,'$.proof')
                FROM main.operation_deduplication m JOIN main.operations o USING(operation_id)
                WHERE json_valid(m.receipt_json) AND json_extract(m.receipt_json,'$.kind')='secret.change'
                    AND json_extract(m.receipt_json,'$.secretId')=$id AND m.subject=$subject AND m.request_digest=$digest;
                """;
            var expected = SecretFieldOperation.Identity(secret, key, reference.Revision - 1, SecretDisposition.Set);
            query.Parameters.AddWithValue("$id", secret.ToString("D"));
            query.Parameters.AddWithValue("$subject", expected.SubjectId);
            query.Parameters.AddWithValue("$digest", expected.RequestDigest);
            using var row = query.ExecuteReader();
            if (!row.Read()) throw new IOException("control_credential_producer_unbound");
            var operationId = Guid.ParseExact(row.GetString(0), "D");
            operation = SecretFieldOperation.Identity(operationId, key, reference.Revision - 1, SecretDisposition.Set);
            if (row.GetString(0) != operationId.ToString("D") || row.GetString(1) != operation.SubjectId || row.GetString(2) != operation.RequestDigest ||
                row.GetString(3) != operation.Kind || row.GetString(4) != "completed" || row.GetInt64(5) != reference.Revision ||
                !row.GetBoolean(6) || row.IsDBNull(7) || !FileEffectRows.IsDigest(row.GetString(7)))
                throw new IOException("control_credential_producer_unbound");
            replayProof = row.GetString(7);
            if (row.Read()) throw new IOException("control_credential_producer_unbound");
        }
        transaction.Commit();
        return new(operation, replayProof);
    }

    private sealed record CredentialProducer(NexusPipeline.Core.Operations.OperationIdentity Operation, string ReplayProof);

    private void Invalidate() { _loaded?.Dispose(); _loaded = null; }

    internal IDisposable BeginMutation()
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_mutating) throw new IOException("control_credential_change_pending");
            _mutating = true;
            Invalidate();
            return new MutationScope(this);
        }
    }

    private sealed class MutationScope(ControlBearerVerifier owner) : IDisposable
    {
        private ControlBearerVerifier? _owner = owner;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _owner, null) is { } current)
                lock (current._gate) current._mutating = false;
        }
    }

    public void Dispose()
    { lock (_gate) { if (_disposed) return; _disposed = true; Invalidate(); _service.ReleaseControlBearer(this); } }

    private sealed record LoadedCredential(SecretFieldReference Reference, CredentialProducer Producer, RecoveryProjection Recovery,
        byte[] Digest, SecretPayloadLease Payload) : IDisposable
    {
        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(Digest);
            Payload.Dispose();
        }
    }

    internal static bool ValidToken(ReadOnlySpan<char> value)
    {
        if (value.Length is < 4 or > 256) return false;
        foreach (var character in value)
            if (!(character is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_')) return false;
        return true;
    }
}

[SupportedOSPlatform("windows")]
public sealed class VerifiedControlBearer
{
    private readonly ControlBearerVerifier _owner;
    private readonly SecretFieldReference _reference;
    internal SecretFieldReference Reference => _reference;
    internal VerifiedControlBearer(ControlBearerVerifier owner, SecretFieldReference reference)
    { _owner = owner; _reference = reference; }
    public void RequireCurrent() => RequireCurrent(CancellationToken.None);
    internal void RequireCurrent(CancellationToken cancellation) => _owner.RequireCurrent(this, _reference, cancellation);
    public void RequireSameCurrent(VerifiedControlBearer original)
    {
        if (original is null || !ReferenceEquals(_owner, original._owner) || _reference != original._reference)
            throw new UnauthorizedAccessException("control_credential_identity_changed");
        RequireCurrent();
    }
    public IDisposable EnterRequest() => EnterRequest(CancellationToken.None);
    internal IDisposable EnterRequest(CancellationToken cancellation) => _owner.EnterRequest(this, _reference, cancellation);
}

internal sealed class ControlBearerRequest(VerifiedControlBearer credential, ControlBearerRequest? previous, Action release) : IDisposable
{
    private int _disposed;
    internal VerifiedControlBearer Credential { get; } = credential;
    internal bool IsActive => Volatile.Read(ref _disposed) == 0 && (previous?.IsActive ?? true);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) release();
    }
}

internal sealed class ControlPublicationScope(ControlBearerRequest request, ResourceOperationBorrow held,
    RecoveryProjection original, Func<RecoveryProjection> readRecovery, Action release) : IDisposable
{
    private RecoveryProjection? _blocked;
    private int _disposed;

    internal void BindRecovery(RecoveryProjection blocked)
    {
        held.VerifyHeld();
        if (!request.IsActive || Volatile.Read(ref _disposed) != 0 || _blocked is not null || !original.IsReady ||
            blocked.IsReady || blocked.Revision != original.Revision + 1 || !ReferenceEquals(readRecovery(), blocked) ||
            blocked.GlobalBlockReason != "secret_document_publication_in_progress")
            throw new IOException("control_publication_unbound");
        _blocked = blocked;
    }

    internal bool Allows(VerifiedControlBearer credential, ControlBearerRequest? current, RecoveryProjection generation)
    {
        if (Volatile.Read(ref _disposed) != 0 || !request.IsActive || !ReferenceEquals(request, current) ||
            !ReferenceEquals(request.Credential, credential) ||
            !ReferenceEquals(original, generation) && !ReferenceEquals(_blocked, generation)) return false;
        held.VerifyHeld(); return true;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { held.Dispose(); } finally { release(); }
    }
}
