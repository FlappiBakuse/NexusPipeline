using NexusPipeline.Platform.Maintenance;
using System.Collections.Immutable;
using System.Runtime.Versioning;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Notifications;

[SupportedOSPlatform("windows")]
public sealed class NotificationCatalogService
{
    private readonly RuntimeInstance _instance;
    private readonly NexusStateDatabase _database;
    private readonly InstanceLease _lease;
    private readonly ResourceLeaseManager _resources;
    private readonly RecoveryIndex _index;
    private readonly ContractReader _contracts;
    private readonly ISecretPreparationObserver? _observer;
    private readonly SecretOperationFlights _flights = new();
    private static readonly ResourceClaim[] Claims = [new("notifications:catalog", ResourceClaimMode.Mutation),
        new("secrets:fields", ResourceClaimMode.Mutation)];

    public NotificationCatalogService(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ResourceLeaseManager resources, RecoveryIndex index, ContractReader contracts, ISecretPreparationObserver? observer)
    {
        lease.VerifyHeld(instance);
        _ = new SecretFieldStore(instance, database, null);
        if (!resources.UsesRecoveryIndex(index)) throw new IOException("notification_resource_index_unbound");
        _instance = instance; _database = database; _lease = lease; _resources = resources; _index = index;
        _contracts = contracts; _observer = observer;
    }

    public NotificationTaskCatalog Read()
    {
        _lease.VerifyHeld(_instance);
        return NotificationConfigDocument.Read(_instance).Catalog();
    }

    public NotificationTargetCatalog ReadTargets()
    {
        _lease.VerifyHeld(_instance);
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var document = NotificationConfigDocument.Read(connection, transaction);
        var saved = document.Catalog();
        return new(saved.Revision, saved.Tasks.Select(task => new NotificationTargetState(task.Id, task.Revision,
            task.Name, task.IsEnabled, NotificationReadiness.Configured(task, field => document.SecretId(task.Id, field) is { } secret &&
                SecretFieldRows.ReadField(connection, transaction, SecretFieldKey.NotificationTask(_instance.InstanceId, task.Id, field)).SecretId == secret),
            task.Kind)).ToImmutableArray());
    }

    public ValueTask<NotificationTaskCatalog> SaveAsync(Guid operationId, string subject, long expectedCatalogRevision, Guid taskId,
        long expectedTaskRevision, NotificationTaskInput input, IReadOnlyList<NotificationSecretEdit> secrets, CancellationToken cancellationToken) =>
        ApplyAsync(operationId, subject, new(NotificationCatalogChange.Save, expectedCatalogRevision, taskId, expectedTaskRevision,
            input, [], null), secrets, cancellationToken);

    public ValueTask<NotificationTaskCatalog> DeleteAsync(Guid operationId, string subject, long expectedCatalogRevision, Guid taskId,
        long expectedTaskRevision, CancellationToken cancellationToken) =>
        ApplyAsync(operationId, subject, new(NotificationCatalogChange.Delete, expectedCatalogRevision, taskId, expectedTaskRevision,
            null, [], null), [], cancellationToken);

    public ValueTask<NotificationTaskCatalog> ReorderAsync(Guid operationId, string subject, long expectedCatalogRevision,
        IReadOnlyList<Guid> order, CancellationToken cancellationToken) =>
        ApplyAsync(operationId, subject, new(NotificationCatalogChange.Reorder, expectedCatalogRevision, null, null,
            null, order.ToImmutableArray(), null), [], cancellationToken);

    public ValueTask<NotificationTaskCatalog> SetMaximumAsync(Guid operationId, string subject, long expectedCatalogRevision,
        int maximum, CancellationToken cancellationToken) =>
        ApplyAsync(operationId, subject, new(NotificationCatalogChange.Limit, expectedCatalogRevision, null, null,
            null, [], maximum), [], cancellationToken);

    private async ValueTask<NotificationTaskCatalog> ApplyAsync(Guid operationId, string subject, NotificationCatalogRequest request,
        IReadOnlyList<NotificationSecretEdit> secrets, CancellationToken cancellationToken)
    {
        _lease.VerifyHeld(_instance); cancellationToken.ThrowIfCancellationRequested();
        NotificationCatalogPreparation.RequireEdits(request, secrets);
        _ = new OperationIdentity(operationId, subject, new string('0', 64), NotificationPublicationCodec.Kind(request.Change));
        using var flight = await _flights.EnterAsync(operationId, cancellationToken).ConfigureAwait(false);
        var replay = Lookup(operationId, subject, request, secrets);
        if (replay is not null) return replay;
        var admitted = _resources.TryAcquire(operationId, Claims);
        using var root = admitted.Lease ?? throw new InvalidOperationException(admitted.Denial == ResourceLeaseDenial.Conflict
            ? "notification_resource_conflict" : "notification_host_unavailable");
        using var prepared = new NotificationCatalogPreparation(_instance, _database)
            .Freeze(operationId, subject, request, secrets, _observer);
        cancellationToken.ThrowIfCancellationRequested();
        using var cleanup = new NotificationRetirementCleanup(_instance, _database, _contracts, _resources,
            prepared.Publication.Document.Secrets.Where(change => change.Retirement?.Plan is not null)
                .Select(change => change.Retirement!.Plan!));
        var acceptance = new NotificationCatalogAcceptance(_instance, _database);
        var retires = prepared.Retirements.Any();
        if (retires) _index.BlockUnknown("notification_publication_in_progress");
        try
        {
            if (!acceptance.Accept(prepared, DateTimeOffset.UtcNow))
                return Lookup(operationId, subject, request, secrets) ?? throw new IOException("notification_original_result_missing");
            cleanup.Finish(_instance, _database, _contracts, _lease, _index);
            foreach (var child in prepared.Payloads.Keys) _observer?.Reached(SecretPreparationPoint.Published, child);
            return prepared.Publication.After.Catalog;
        }
        finally { if (retires) PublishRecovery(); }
    }

    private NotificationTaskCatalog? Lookup(Guid operationId, string subject, NotificationCatalogRequest request,
        IReadOnlyList<NotificationSecretEdit> secrets)
    {
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        var receipt = NotificationCatalogRows.ReadReceipt(connection, null, operationId);
        if (receipt is null) return null;
        if (receipt.Subject != subject) throw new OperationConflictException();
        var saved = new NotificationPublicationCodec(_instance).Read(receipt.Reference);
        if (saved.Document.OperationId != operationId || saved.Document.SubjectId != subject ||
            saved.Document.RequestDigest != receipt.Digest) throw new IOException("notification_publication_unbound");
        if (!NotificationCatalogCodec.Encode(saved.Document.Request).AsSpan().SequenceEqual(NotificationCatalogCodec.Encode(request)))
            throw new OperationConflictException();
        var source = new NotificationCatalogPreparation(_instance, _database).ReadSecrets(request, secrets, operationId,
            field => saved.Document.Secrets.Single(item => item.Field == field).Before);
        if (NotificationPublicationCodec.Digest(_instance.InstanceId, subject, request, source) != saved.Document.RequestDigest)
            throw new OperationConflictException();
        return saved.After.Catalog;
    }

    private void PublishRecovery()
    {
        try
        {
            new RecoveryCoordinator(new OperationRecoveryStore(_database),
                new OperationStateRecoveryEvidence(_instance, new(_instance, _contracts), _database), _index, null).VerifyAndPublish();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        { _index.BlockUnknown("notification_publication_reconciliation_required"); }
    }
}
