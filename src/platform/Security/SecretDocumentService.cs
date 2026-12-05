using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Extensibility.State;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Security;

[SupportedOSPlatform("windows")]
internal sealed class SecretDocumentService(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
    ResourceLeaseManager resources, RecoveryIndex recovery, ContractReader contracts, ISecretPreparationObserver? observer,
    SecretFieldService? secretService)
{
    private readonly SecretOperationFlights _flights = new();

    internal async ValueTask<DocumentCommit> WriteAsync(Guid operationId, string subject, string extensionId, string name,
        long expectedRevision, ReadOnlyMemory<byte> json, IReadOnlyList<SecretDocumentEdit> edits, Action requireCaller, CancellationToken cancellation,
        AcceptedExecutionRun? execution, Extensions.ProjectChoicePublication? projectChoice)
    {
        lease.VerifyHeld(instance); cancellation.ThrowIfCancellationRequested(); requireCaller();
        using var flight = await _flights.EnterAsync(operationId, cancellation).ConfigureAwait(false);
        var preparation = new SecretDocumentPreparation(instance, database, contracts);
        var replay = Find(operationId);
        var inputs = preparation.Inputs(operationId, subject, extensionId, name, expectedRevision, json, edits, replay, projectChoice);
        if (replay is not null)
        {
            if (inputs.RequestDigest != replay.Document.RequestDigest) throw new OperationConflictException();
            if (new SecretDocumentPublisher(instance, database, contracts).Status(replay) != "completed")
                throw new IOException("secret_document_publication_pending");
            return new(operationId, replay.Document.ExpectedRevision + 1, replay.Document.Content.Sha256, false);
        }
        ResourceClaim[] claims = [new("extension-data:" + extensionId, ResourceClaimMode.Mutation), new("secrets:fields", ResourceClaimMode.Mutation)];
        var admitted = execution is null ? resources.TryAcquire(operationId, claims) : resources.TryContinueRun(execution, operationId, claims);
        using var root = admitted.Lease ?? throw new IOException("secret_document_resource_unavailable");
        using var prepared = preparation.Freeze(inputs, edits, cancellation, observer);
        requireCaller(); cancellation.ThrowIfCancellationRequested();
        var publisher = new SecretDocumentPublisher(instance, database, contracts);
        using var cleanup = new SecretRetirementCleanup(instance, database, contracts, resources,
            prepared.Source.Document.Secrets.Where(change => change.Retirement?.Plan is not null)
                .Select(change => change.Retirement!.Plan!));
        secretService?.RequireOwner(instance, database, lease, resources);
        using var authorization = secretService?.BeginDocumentPublication(root, extensionId);
        using var proof = new PreparedDocumentCommit(instance, contracts, prepared);
        try
        {
            var result = database.Write((connection, transaction) =>
            {
                requireCaller(); cancellation.ThrowIfCancellationRequested();
                if (!AcceptInside(connection, transaction, prepared)) throw new OperationConflictException();
                return publisher.CommitInside(connection, transaction, proof, requireCaller);
            }, durable: true);
            foreach (var retirement in proof.Retirements) retirement.Materialize(database);
            foreach (var operation in prepared.Payloads.Keys) observer?.Reached(SecretPreparationPoint.Published, operation);
            cleanup.Finish(instance, database, contracts, lease, recovery);
            return result;
        }
        finally { PublishRecovery(); }
    }

    internal DocumentCommit? ReadCommit(Guid operation, string extensionId, string subject)
    {
        lease.VerifyHeld(instance);
        var source = Find(operation);
        if (source is null || source.Document.ExtensionId != extensionId || source.Document.SubjectId != subject) return null;
        if (new SecretDocumentPublisher(instance, database, contracts).Status(source) != "completed") return null;
        return new(operation, source.Document.ExpectedRevision + 1, source.Document.Content.Sha256, false);
    }

    private BoundSecretDocument? Find(Guid operation)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        var reference = SecretDocumentRows.Find(connection, null, operation);
        return reference is null ? null : new SecretDocumentFormat(instance, contracts).Read(reference);
    }

    private bool AcceptInside(Microsoft.Data.Sqlite.SqliteConnection connection, Microsoft.Data.Sqlite.SqliteTransaction transaction, PreparedSecretDocument prepared)
    {
        if (prepared.Source.Document.ProjectChoice is { } project)
            Extensions.ProjectChoicePublisher.Before(instance, database, contracts, connection, transaction, project);
        if (!SecretDocumentRows.Accept(connection, transaction, prepared.Source, database.ExtensionAssets)) return false;
        var document = prepared.Source.Document;
        foreach (var change in document.Secrets)
        {
            var operation = SecretFieldStore.Identity(change.OperationId, new(document.ExtensionId, change.SubjectId, change.Field), change.Before.Revision, change.Disposition);
            if (!OperationRows.Accept(connection, transaction, operation, DateTimeOffset.UtcNow).IsNew)
                throw SecretDocumentFormat.Invalid();
        }
        return true;
    }

    private void PublishRecovery()
    {
        try { new RecoveryCoordinator(new OperationRecoveryStore(database), new OperationStateRecoveryEvidence(instance, new(instance, contracts), database), recovery, null).VerifyAndPublish(); }
        catch (Exception error) when (error is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        { recovery.BlockUnknown("secret_document_reconciliation_required"); }
    }
}
