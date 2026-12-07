using System.Collections.Immutable;
using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Extensibility.State;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Security;

internal sealed record SecretDocumentEdit(Guid SubjectId, string Field, long ExpectedRevision, SecretDisposition Disposition, SecretValue? Value);

[SupportedOSPlatform("windows")]
internal sealed class SecretDocumentService(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
    ResourceLeaseManager resources, ContractReader contracts, ISecretPreparationObserver? observer,
    SecretFieldService? secretService)
{
    private readonly SecretOperationFlights _flights = new();

    internal async ValueTask<DocumentCommit> WriteAsync(Guid operationId, string subject, string extensionId, string name,
        long expectedRevision, ReadOnlyMemory<byte> json, IReadOnlyList<SecretDocumentEdit> edits, Action requireCaller,
        CancellationToken cancellation, AcceptedExecutionRun? execution, ProjectChoicePublication? projectChoice)
    {
        lease.VerifyHeld(instance);
        cancellation.ThrowIfCancellationRequested();
        requireCaller();
        if (operationId == Guid.Empty || expectedRevision is < 0 or >= ExtensionDocumentRows.MaximumRevision ||
            json.Length is < 1 or > 1048576 || edits.Count > 32 ||
            edits.Select(edit => (edit.SubjectId, edit.Field)).Distinct().Count() != edits.Count)
            throw new ArgumentException("secret_document_request_invalid");
        Core.Extensions.ExtensionIdentifiers.Require(extensionId);
        ExtensionDataNames.Require(name);
        var content = json.ToArray();
        using var parsed = StrictJson.Parse(content);
        var reference = BlobReference.Content(ExtensionDocumentRows.Digest(content), content.Length);
        if (projectChoice is not null) ProjectChoicePublisher.Validate(projectChoice, operationId, name, reference);
        else if (name.StartsWith("project-choice-", StringComparison.Ordinal)) throw SecretDocumentRows.Invalid();

        using var flight = await _flights.EnterAsync(operationId, cancellation).ConfigureAwait(false);
        var replay = Find(operationId);
        var receipt = Describe(subject, extensionId, name, expectedRevision, reference, edits, operationId, replay, projectChoice);
        if (replay is not null)
        {
            if (receipt.RequestDigest != replay.RequestDigest) throw new OperationConflictException();
            return Replay(replay);
        }

        ResourceClaim[] claims =
            [new("extension-data:" + extensionId, ResourceClaimMode.Mutation), new("secrets:fields", ResourceClaimMode.Mutation)];
        var admitted = execution is null ? resources.TryAcquire(operationId, claims) : resources.TryContinueRun(execution, operationId, claims);
        using var root = admitted.Lease ?? throw new IOException("secret_document_resource_unavailable");
        secretService?.RequireOwner(instance, database, lease, resources);
        using var authorization = secretService?.BeginDocumentPublication(root, extensionId);
        var files = new SecretPayloadFiles(instance, new());
        var staged = new List<SecretPayloadLease>();
        try
        {
            var mutations = receipt.Secrets.ToBuilder();
            for (var index = 0; index < mutations.Count; index++)
            {
                cancellation.ThrowIfCancellationRequested();
                var change = mutations[index];
                var key = new SecretFieldKey(extensionId, change.SubjectId, change.Field);
                Guid? candidate = null;
                if (change.Disposition == SecretDisposition.Set)
                {
                    var edit = edits.Single(item => item.SubjectId == change.SubjectId && item.Field == change.Field);
                    var payload = files.WriteCandidate(key, edit.Value!);
                    staged.Add(payload);
                    candidate = payload.Identity.SecretId;
                    observer?.Reached(SecretPreparationPoint.CiphertextFlushed, change.OperationId);
                }
                mutations[index] = change with
                {
                    After = SecretMutationPolicy.Apply(change.Before, change.Before.Revision, change.Disposition, candidate)
                };
            }
            receipt = receipt with { Secrets = mutations.ToImmutable() };
            var commit = database.Write((connection, transaction) =>
            {
                requireCaller();
                cancellation.ThrowIfCancellationRequested();
                if (!OperationRows.Accept(connection, transaction, receipt.Identity, DateTimeOffset.UtcNow).IsNew)
                    throw new OperationConflictException();
                foreach (var change in receipt.Secrets)
                {
                    var key = new SecretFieldKey(extensionId, change.SubjectId, change.Field);
                    SecretFieldRows.RequireReference(connection, transaction, key, change.Before);
                    var child = SecretFieldStore.Identity(change.OperationId, key, change.Before.Revision, change.Disposition);
                    if (!OperationRows.Accept(connection, transaction, child, DateTimeOffset.UtcNow).IsNew)
                        throw new OperationConflictException();
                    SecretFieldStore.WriteResult(connection, transaction, child, key, change.After, null, change.ResultReadable, change.ReplayProof);
                }
                if (projectChoice is not null)
                    ProjectChoicePublisher.Commit(instance, database, contracts, connection, transaction, operationId, subject, projectChoice);
                if (new RuntimePayloadStore(instance, contracts).PersistContent(content, cancellation) != reference)
                    throw SecretDocumentRows.Invalid();
                var result = ExtensionDocumentRows.WriteAccepted(connection, transaction, receipt.Identity, extensionId, name,
                    expectedRevision, content, reference.Sha256, database.ExtensionAssets, recordCommit: true);
                SecretDocumentRows.Insert(connection, transaction, receipt);
                return result;
            }, durable: true);
            foreach (var change in receipt.Secrets)
            {
                if (change.Disposition != SecretDisposition.Keep) files.Reclaim(database, change.Before.SecretId);
                if (change.Disposition == SecretDisposition.Set) observer?.Reached(SecretPreparationPoint.Published, change.OperationId);
            }
            return commit;
        }
        finally
        {
            foreach (var candidate in staged) candidate.Dispose();
            foreach (var candidate in staged) files.Reclaim(database, candidate.Identity.SecretId);
        }
    }

    internal DocumentCommit? ReadCommit(Guid operationId, string extensionId, string subject)
    {
        lease.VerifyHeld(instance);
        var receipt = Find(operationId);
        return receipt is null || receipt.ExtensionId != extensionId || receipt.SubjectId != subject ? null : Replay(receipt);
    }

    private SecretDocumentReceipt? Find(Guid operationId)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        return SecretDocumentRows.Find(connection, null, operationId);
    }

    private DocumentCommit Replay(SecretDocumentReceipt receipt)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var commit = SecretDocumentRows.ReadCommit(connection, transaction, receipt);
        if (receipt.ProjectChoice is { } project)
            ProjectChoicePublisher.RequireCompleted(instance, database, contracts, connection, transaction,
                receipt.OperationId, receipt.SubjectId, project);
        return commit;
    }

    private SecretDocumentReceipt Describe(string subject, string extension, string name, long revision,
        BlobReference content, IReadOnlyList<SecretDocumentEdit> edits, Guid operationId, SecretDocumentReceipt? replay,
        ProjectChoicePublication? projectChoice)
    {
        var changes = ImmutableArray.CreateBuilder<SecretDocumentMutation>(edits.Count);
        var store = new SecretFieldStore(instance, database, null);
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        foreach (var edit in edits.OrderBy(value => value.SubjectId).ThenBy(value => value.Field, StringComparer.Ordinal))
        {
            var key = new SecretFieldKey(extension, edit.SubjectId, edit.Field);
            if (!Enum.IsDefined(edit.Disposition) || (edit.Disposition == SecretDisposition.Set) != (edit.Value is not null))
                throw new ArgumentException("secret_document_edit_invalid");
            var prior = replay?.Secrets.SingleOrDefault(change => change.SubjectId == edit.SubjectId && change.Field == edit.Field);
            if (replay is not null && prior is null) throw new OperationConflictException();
            var state = prior is null ? store.GetStateAsync(key, default).GetAwaiter().GetResult() : null;
            var before = prior?.Before ?? new SecretFieldReference(state!.Revision, state.SecretId);
            if (edit.ExpectedRevision != before.Revision)
            {
                if (replay is not null) throw new OperationConflictException();
                throw new InvalidOperationException("secret_revision_conflict");
            }
            var child = SecretDocumentRows.Child(operationId, edit.SubjectId, edit.Field);
            var proof = edit.Value is null ? null : CredentialIdentity.Compute(instance, connection,
                SecretFieldStore.Identity(child, key, before.Revision, edit.Disposition), edit.Value);
            changes.Add(new(edit.SubjectId, edit.Field, child, edit.Disposition, before, before,
                edit.Disposition == SecretDisposition.Set || edit.Disposition == SecretDisposition.Keep && (prior?.ResultReadable ?? state!.IsReadable),
                proof));
        }
        var receipt = new SecretDocumentReceipt(instance.InstanceId, operationId, subject, extension, name, revision,
            content, changes.MoveToImmutable(), projectChoice, "");
        return receipt with { RequestDigest = SecretDocumentRows.Digest(receipt) };
    }
}
