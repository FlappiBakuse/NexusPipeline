using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Automation;

public sealed class AutomationDefinitionService(RuntimeInstance instance, ContractReader contracts, NexusStateDatabase database,
    InstanceLease instanceLease, ResourceLeaseManager resources, RecoveryIndex index, NexusPipeline.Platform.Storage.Recovery.PayloadApplyRoots? payloadRoots)
{
    public AutomationCatalog Read() => new AutomationDefinitionStore(database).Read();
    public long ReadRevision() => new AutomationDefinitionStore(database).ReadRevision();

    internal AutomationDeclarations ReadDeclarations(Guid[] queues, Guid[] scripts) =>
        AutomationDeclarationRows.Read(database, queues, scripts);

    internal AutomationChangeResult Reorder(Guid operationId, string subject, AutomationReorder reorder, DateTimeOffset acceptedAt,
        Action requireWrite)
    {
        VerifyInstance();
        reorder.Validate();
        var store = new AutomationDefinitionStore(database);
        var operation = AutomationDefinitionStore.ReorderIdentity(operationId, subject, reorder);
        var (existing, extensions) = store.ReadReorderInputs(operation, reorder.Kind);
        if (existing is not null) return existing;
        var claims = extensions.Select(id => new ResourceClaim("extension:" + id, ResourceClaimMode.Reference))
            .Append(new("automation:definitions", ResourceClaimMode.Mutation)).ToArray();
        using var lease = Acquire(operation, claims);
        if (store.ReadRevision() != reorder.ExpectedCatalogRevision)
            return store.Lookup(operation) ?? throw new AutomationConflictException();
        using var listings = SpecializedScriptPolicy.Capture(instance, database, contracts, payloadRoots, extensions);
        return store.CommitReorder(operation, reorder, acceptedAt, listings, requireWrite);
    }

    public AutomationChangeResult? ReadAccepted(OperationIdentity operation, AutomationChanges changes)
        => ReadAccepted(operation, changes, null);

    internal AutomationChangeResult? ReadAccepted(OperationIdentity operation, AutomationChanges changes, IReadOnlyList<Guid>? drafts)
    {
        VerifyInstance();
        return new AutomationDefinitionStore(database).Lookup(operation, changes, drafts);
    }

    public AutomationChangeResult Change(OperationIdentity operation, AutomationChanges changes, DateTimeOffset acceptedAt)
        => Change(operation, changes, acceptedAt, null, null);

    internal AutomationChangeResult Change(OperationIdentity operation, AutomationChanges changes, DateTimeOffset acceptedAt,
        IReadOnlyList<Guid>? ids, BindingDrafts? drafts)
    {
        VerifyInstance();
        var store = new AutomationDefinitionStore(database);
        var existing = store.Lookup(operation, changes, ids);
        if (existing is not null) return existing;
        var claims = changes.Scripts.Where(script => script.ExtensionId is not null).Select(script =>
            new ResourceClaim("extension:" + script.ExtensionId, ResourceClaimMode.Reference))
            .Append(new("automation:definitions", ResourceClaimMode.Mutation));
        if (ids is not null) claims = claims.Concat(drafts!.Claims(ids, operation.SubjectId));
        using var lease = Acquire(operation, claims.Distinct().ToArray());
        try
        {
            AutomationChangeResult result;
            using (SpecializedScriptPolicy.HoldAndRequire(instance, database, contracts, payloadRoots, changes.Scripts))
                result = ids is null ? store.Commit(operation, changes, acceptedAt)
                    : store.CommitDrafts(operation, changes, acceptedAt, ids, drafts!);
            if (!result.CleanupJournalIds.IsEmpty)
            {
                var evidence = new OperationStateRecoveryEvidence(instance, new(instance, contracts), database);
                new RecoveryCoordinator(new OperationRecoveryStore(database), evidence, index, null).VerifyAndPublish();
            }
            return result;
        }
        catch
        {
            try
            {
                if (new OperationRecoveryStore(database).ReadHistory(false, "").Any(value => value.OperationId == operation.OperationId))
                    index.BlockUnknown("automation_cleanup_reconciliation_required");
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
                { index.BlockUnknown("automation_cleanup_reconciliation_required"); }
            throw;
        }
    }

    private void VerifyInstance()
    {
        instanceLease.VerifyHeld(instance);
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot)
            throw new IOException("automation_service_instance_unbound");
    }

    private ResourceOperationLease Acquire(OperationIdentity operation, ResourceClaim[] claims)
    {
        var admission = instanceLease.PublishExecution(() => resources.TryAcquire(operation.OperationId, claims));
        return admission.Lease ?? throw new AutomationDefinitionException(admission.Denial == ResourceLeaseDenial.Conflict
            ? "automation_resource_conflict" : "automation_host_unavailable");
    }
}
