using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Core.Maintenance;

namespace NexusPipeline.Platform.Configuration;

public sealed class ConfigurationBatchService
{
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly ConfigurationRevisionStore _revisions;
    private readonly IBatchPersistenceObserver? _observer;
    private readonly InstanceLease? _lease;
    private readonly ResourceLeaseManager? _resources;

    internal ConfigurationBatchService(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        IBatchPersistenceObserver? observer)
    { _instance = instance; _database = database; _revisions = new(instance, database, contracts); _observer = observer; }

    public ConfigurationBatchService(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts,
        InstanceLease lease, ResourceLeaseManager resources, IBatchPersistenceObserver? observer)
        : this(instance, database, contracts, observer)
    {
        lease.VerifyHeld(instance);
        _lease = lease;
        _resources = resources;
    }

    public ConfigurationBatchResult Save(OperationIdentity operation, ConfigurationRevisionBatch batch, DateTimeOffset acceptedAt)
    {
        var resources = _resources ?? throw new InvalidOperationException("configuration_batch_admission_unbound");
        _lease!.VerifyHeld(_instance);
        batch = RevisionBatchPolicy.Freeze(batch);
        if (Lookup(operation, batch) is { } replay) return replay;
        var claims = batch.Changes.SelectMany(change => ConfigurationRevisionService.Claims(change.Address)).Distinct().ToArray();
        var admission = resources.TryAcquire(operation.OperationId, claims);
        using var lease = admission.Lease ?? throw new ConfigurationException(admission.Denial == ResourceLeaseDenial.Conflict
            ? "configuration_resource_conflict" : "configuration_host_unavailable");
        using var prepared = Prepare(batch);
        return Commit(operation, prepared, acceptedAt);
    }

    public static OperationIdentity Identity(Guid operationId, string subject, ConfigurationRevisionBatch batch)
    {
        batch = RevisionBatchPolicy.Freeze(batch);
        var kind = SourceDigest(batch) is null ? "configuration.save-batch" :
            batch.Changes.All(change => change.Kind == ConfigurationUpdateKind.Manual) ? "configuration.import-batch" :
            batch.Changes.All(change => change.Kind == ConfigurationUpdateKind.Repair) ? "configuration.patch-batch" :
            throw new ConfigurationException("configuration_batch_source_invalid");
        return new(operationId, subject, Digest(batch), kind);
    }

    public PreparedConfigurationBatch Prepare(ConfigurationRevisionBatch batch)
    {
        batch = RevisionBatchPolicy.Freeze(batch);
        var items = new List<PreparedConfigurationRevision>();
        try
        {
            foreach (var change in batch.Changes) items.Add(_revisions.Prepare(change));
            return new(_instance, batch, items);
        }
        catch { for (var index = items.Count - 1; index >= 0; index--) items[index].Dispose(); throw; }
    }

    internal ConfigurationBatchResult? LookupImported(Guid operationId, string subject, long bindingRevision,
        IReadOnlyList<(ConfigurationAddress Address, long ExpectedRevision, string Digest)> sources)
    {
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT subject_id,operation_kind,status,request_digest FROM main.operations WHERE operation_id=$operation;";
        command.Parameters.AddWithValue("$operation", operationId.ToString("D"));
        string operationDigest;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) return null;
            if (row.GetString(0) != subject || row.GetString(1) != "configuration.import-batch" || row.GetString(2) != "completed")
                throw new OperationConflictException();
            operationDigest = row.GetString(3);
        }
        var stored = ConfigurationBatchReceipt.Read(connection, transaction, operationId);
        if (stored.SourceRequestDigest != SourceDigest(sources.Select(source => (source.Address, source.Digest)).ToArray()) ||
            !stored.Items.Select(item => item.Address).SequenceEqual(sources.Select(item => item.Address)))
            throw new OperationConflictException();
        var result = ReadResult(connection, transaction, operationId, stored);
        var batch = RevisionBatchPolicy.Freeze(new(sources.Select(source =>
        {
            var saved = result.Items.Single(item => item.Saved.Address == source.Address).Saved;
            return new ConfigurationRevisionChange(source.Address, source.ExpectedRevision, bindingRevision, saved.Contract,
                saved.Tree, ConfigurationUpdateKind.Manual) { SourceRequestDigest = source.Digest };
        }).ToImmutableArray()));
        RequireIdentity(new(operationId, subject, operationDigest, "configuration.import-batch"), batch);
        RequireResult(result, batch);
        return result;
    }

    public ConfigurationBatchResult? Lookup(OperationIdentity operation, ConfigurationRevisionBatch batch)
    {
        batch = RevisionBatchPolicy.Freeze(batch);
        RequireIdentity(operation, batch);
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        return OperationRows.ReadExisting(connection, transaction, operation) is null ? null : ReadResult(connection, transaction, operation.OperationId, batch);
    }

    internal ConfigurationBatchResult? LookupSource(Guid operationId, string subject,
        IReadOnlyList<BatchSourceRequest> sources)
    {
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT subject_id,operation_kind,status,request_digest FROM main.operations WHERE operation_id=$operation;";
        command.Parameters.AddWithValue("$operation", operationId.ToString("D"));
        string operationDigest;
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) return null;
            if (row.GetString(0) != subject || row.GetString(1) != "configuration.patch-batch" || row.GetString(2) != "completed")
                throw new OperationConflictException();
            operationDigest = row.GetString(3);
        }
        var stored = ConfigurationBatchReceipt.Read(connection, transaction, operationId);
        if (stored.SourceRequestDigest != SourceDigest(sources.Select(source => (source.Address, source.Digest)).ToArray()) ||
            !stored.Items.Select(item => item.Address).SequenceEqual(sources.Select(item => item.Address)))
            throw new OperationConflictException();
        var result = ReadResult(connection, transaction, operationId, stored);
        var batch = RevisionBatchPolicy.Freeze(new(sources.Select(source => new ConfigurationRevisionChange(source.Address,
            source.ExpectedRevision, source.ExpectedBindingRevision, source.Contract,
            result.Items.Single(item => item.Saved.Address == source.Address).Saved.Tree, ConfigurationUpdateKind.Repair)
            { SourceRequestDigest = source.Digest }).ToImmutableArray()));
        RequireIdentity(new(operationId, subject, operationDigest, "configuration.patch-batch"), batch);
        RequireResult(result, batch);
        return result;
    }

    public ConfigurationBatchResult Commit(OperationIdentity operation, PreparedConfigurationBatch prepared, DateTimeOffset acceptedAt) =>
        CommitChecked(operation, prepared, [], acceptedAt, null, null);

    internal ConfigurationBatchResult CommitChecked(OperationIdentity operation, PreparedConfigurationBatch prepared,
        IReadOnlyList<ConfigurationReadStamp> readSet, DateTimeOffset acceptedAt, Action? requireCurrent,
        IReadOnlyDictionary<ConfigurationAddress, AutomationPath>? upstream) =>
        prepared.Use((batch, manifests) =>
        {
            if (prepared.InstanceId != _instance.InstanceId || prepared.RuntimeRoot != _instance.RuntimeRoot)
                throw new IOException("configuration_preparation_instance_unbound");
            RequireIdentity(operation, batch);
            _observer?.Reached(BatchPersistencePoint.Prepared, operation.OperationId, -1);
            requireCurrent?.Invoke();
            var result = _database.Write((connection, transaction) =>
            {
                var accepted = OperationRows.Accept(connection, transaction, operation, acceptedAt);
                if (!accepted.IsNew) return ReadResult(connection, transaction, operation.OperationId, batch);
                _revisions.RequireReadSet(connection, transaction, readSet);
                _observer?.Reached(BatchPersistencePoint.OperationAccepted, operation.OperationId, -1);
                requireCurrent?.Invoke();
                var published = PublishInside(connection, transaction, operation.OperationId, batch, manifests, upstream);
                requireCurrent?.Invoke();
                using var complete = connection.CreateCommand();
                complete.Transaction = transaction;
                complete.CommandText = "UPDATE main.operations SET status='completed' WHERE operation_id=$operation;";
                complete.Parameters.AddWithValue("$operation", operation.OperationId.ToString("D"));
                complete.ExecuteNonQuery();
                return published;
            }, durable: true);
            if (result.IsNew) _observer?.Reached(BatchPersistencePoint.TransactionCommitted, operation.OperationId, -1);
            return result;
        });

    internal ConfigurationBatchResult PublishInside(SqliteConnection connection, SqliteTransaction transaction, Guid operationId,
        ConfigurationRevisionBatch batch, IReadOnlyList<BlobReference> manifests,
        IReadOnlyDictionary<ConfigurationAddress, AutomationPath>? upstream)
    {
        var items = ImmutableArray.CreateBuilder<ConfigurationSaveResult>(batch.Changes.Length);
        for (var index = 0; index < batch.Changes.Length; index++)
        {
            var change = batch.Changes[index];
            var (saved, changed, delta) = _revisions.Publish(connection, transaction, change, manifests[index], upstream?.GetValueOrDefault(change.Address));
            items.Add(new(operationId, saved, delta, IsNew: true) { HasChanges = changed });
            _observer?.Reached(BatchPersistencePoint.ItemPublished, operationId, index);
        }
        var result = new ConfigurationBatchResult(operationId, items.MoveToImmutable(), true);
        ConfigurationBatchReceipt.Write(connection, transaction, operationId, new(SourceDigest(batch),
            result.Items.Select(item => new BatchResultItem(item.Saved.Address, item.Saved.Revision, item.HasChanges)).ToArray()));
        return result;
    }

    internal ConfigurationBatchResult ReadResult(SqliteConnection connection, SqliteTransaction transaction, Guid operationId, ConfigurationRevisionBatch batch)
    {
        var stored = ConfigurationBatchReceipt.Read(connection, transaction, operationId);
        if (stored.SourceRequestDigest != SourceDigest(batch) || !stored.Items.Select(row => row.Address).SequenceEqual(batch.Changes.Select(change => change.Address)))
            throw new IOException("configuration_batch_result_unrecognized");
        var result = ReadResult(connection, transaction, operationId, stored);
        RequireResult(result, batch);
        return result;
    }

    internal ConfigurationBatchResult ReadResult(SqliteConnection connection, SqliteTransaction transaction, Guid operationId) =>
        ReadResult(connection, transaction, operationId, ConfigurationBatchReceipt.Read(connection, transaction, operationId));

    private ConfigurationBatchResult ReadResult(SqliteConnection connection, SqliteTransaction transaction, Guid operationId,
        BatchResultMetadata stored) => new(operationId, stored.Items.Select(row => _revisions.ReadSavedResult(connection, transaction,
            operationId, row.Address, row.Revision, row.Changed)).ToImmutableArray(), false);

    private static void RequireIdentity(OperationIdentity operation, ConfigurationRevisionBatch batch)
    { if (operation != Identity(operation.OperationId, operation.SubjectId, batch)) throw new OperationConflictException(); }

    private static void RequireResult(ConfigurationBatchResult result, ConfigurationRevisionBatch batch)
    {
        for (var index = 0; index < batch.Changes.Length; index++)
        {
            var change = batch.Changes[index]; var item = result.Items[index];
            if (item.Saved.Address != change.Address || item.Saved.Revision != change.ExpectedRevision + (item.HasChanges ? 1 : 0) ||
                !item.HasChanges && change.Kind != ConfigurationUpdateKind.Repair || item.Saved.Contract != change.Contract ||
                item.Saved.Tree.Shape != change.Tree.Shape || !item.Saved.Tree.Entries.SequenceEqual(change.Tree.Entries))
                throw new IOException("configuration_batch_result_unrecognized");
        }
    }
    private static string Digest(ConfigurationRevisionBatch batch) => Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(batch, null)));

    private static string? SourceDigest(ConfigurationRevisionBatch batch)
    {
        if (batch.Changes.All(change => change.SourceRequestDigest is null)) return null;
        if (batch.Changes.Any(change => change.SourceRequestDigest is null)) throw new ConfigurationException("configuration_batch_source_invalid");
        return SourceDigest(batch.Changes.Select(change => (change.Address, change.SourceRequestDigest!)).ToArray());
    }

    private static string SourceDigest(IReadOnlyList<(ConfigurationAddress Address, string Digest)> sources) =>
        Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(sources.Select(source => new { source.Address, source.Digest }).ToArray(), null)));
}

internal sealed record BatchResultItem(ConfigurationAddress Address, long Revision, bool Changed);
internal sealed record BatchResultMetadata(string? SourceRequestDigest, IReadOnlyList<BatchResultItem> Items);
internal sealed record BatchSourceRequest(ConfigurationAddress Address, long ExpectedRevision,
    long ExpectedBindingRevision, ConfigurationContractStamp Contract, string Digest);

internal static class ConfigurationBatchReceipt
{
    internal static void Write(SqliteConnection connection, SqliteTransaction transaction, Guid operationId, BatchResultMetadata result)
    {
        var json = JsonSerializer.Serialize(result, RuntimeDocumentFile.Json);
        var written = DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO operation_deduplication(subject,operation_id,request_digest,receipt_json)
            SELECT subject_id,operation_id,request_digest,$1 FROM operations WHERE operation_id=$0;
            """, operationId.ToString("D"), json);
        if (written != 1) throw new IOException("configuration_batch_operation_unbound");
    }

    internal static BatchResultMetadata Read(SqliteConnection connection, SqliteTransaction transaction, Guid operationId) =>
        Find(connection, transaction, operationId) ?? throw new IOException("configuration_batch_result_missing");

    internal static BatchResultMetadata? Find(SqliteConnection connection, SqliteTransaction transaction, Guid operationId)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT receipt_json FROM operation_deduplication WHERE operation_id=$0;", operationId.ToString("D"));
        if (command.ExecuteScalar() is not string json) return null;
        BatchResultMetadata? result;
        try { result = JsonSerializer.Deserialize<BatchResultMetadata>(json, RuntimeDocumentFile.Json); }
        catch (JsonException error) { throw new IOException("configuration_batch_result_unrecognized", error); }
        if (result?.Items is not { Count: >= 1 and <= 32 } items ||
            result.SourceRequestDigest is { } digest && !FileTreePolicy.Digest(digest) ||
            items.Any(item => item?.Address is null || item.Revision is < 1 or > 9007199254740991) ||
            items.Select(item => item.Address.BindingId).Distinct().Count() != 1 ||
            !items.Select(item => item.Address.ResourceId).SequenceEqual(items.Select(item => item.Address.ResourceId).Distinct()
                .Order(StringComparer.Ordinal)))
            throw new IOException("configuration_batch_result_unrecognized");
        return result;
    }
}

public enum BatchPersistencePoint { Prepared, OperationAccepted, ItemPublished, TransactionCommitted }

public interface IBatchPersistenceObserver
{
    void Reached(BatchPersistencePoint point, Guid operationId, int resourceOrdinal);
}
