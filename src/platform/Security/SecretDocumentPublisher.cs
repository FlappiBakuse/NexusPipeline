using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Extensibility.State;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using Microsoft.Data.Sqlite;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Security;

[SupportedOSPlatform("windows")]
internal sealed class SecretDocumentPublisher(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
{
    internal string Status(BoundSecretDocument source)
    {
        source = new SecretDocumentFormat(instance, contracts).Read(source.Reference);
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var status = SecretDocumentRows.Status(connection, transaction, source);
        if (status == "accepted") SecretDocumentRows.Before(connection, transaction, source, database.ExtensionAssets);
        else
        {
            var commit = SecretDocumentRows.ReadCommit(connection, transaction, source.Document);
            if (commit.Revision != source.Document.ExpectedRevision + 1 || commit.Sha256 != source.Document.Content.Sha256)
                throw SecretDocumentFormat.Invalid();
            foreach (var change in source.Document.Secrets)
            {
                var operation = SecretFieldStore.Identity(change.OperationId, new(source.Document.ExtensionId, change.SubjectId, change.Field),
                    change.Before.Revision, change.Disposition);
                var result = SecretFieldStore.ReadReplay(connection, transaction, operation, change.ReplayProof);
                if (result is null || result.Revision != change.After.Revision || result.SecretId != change.After.SecretId)
                    throw SecretDocumentFormat.Invalid();
            }
            if (source.Document.ProjectChoice is { } project)
                Extensions.ProjectChoicePublisher.RequireCompleted(instance, database, contracts, connection, transaction,
                    source.Document.OperationId, source.Document.SubjectId, project);
        }
        transaction.Commit(); return status;
    }

    internal DocumentCommit CommitInside(SqliteConnection connection, SqliteTransaction transaction, PreparedDocumentCommit proof, Action requireCaller)
    {
        var source = proof.Source;
        requireCaller(); SecretDocumentRows.Pending(connection, transaction, source, database.ExtensionAssets);
        if (source.Document.ProjectChoice is { } pending)
            Extensions.ProjectChoicePublisher.Before(instance, database, contracts, connection, transaction, pending);
        foreach (var change in source.Document.Secrets)
        {
            var key = new SecretFieldKey(source.Document.ExtensionId, change.SubjectId, change.Field);
            var operation = SecretFieldStore.Identity(change.OperationId, key, change.Before.Revision, change.Disposition);
            if (OperationRows.ReadExisting(connection, transaction, operation)?.Status != "accepted") throw SecretDocumentFormat.Invalid();
            SecretPayloadIdentity? candidate = null;
            if (proof.Payloads.TryGetValue(change.OperationId, out var staged))
            {
                if (change.Disposition != SecretDisposition.Set) throw SecretDocumentFormat.Invalid();
                candidate = SecretFieldStore.RegisterCandidate(connection, transaction, change.OperationId, change.After.SecretId, staged);
            }
            else if (change.Disposition == SecretDisposition.Set) throw SecretDocumentFormat.Invalid();
            SecretFieldStore.WriteResult(connection, transaction, operation, key, change.After, candidate, change.ResultReadable, change.ReplayProof);
        }
        foreach (var retirement in proof.Retirements) retirement.RegisterInside(connection, transaction);
        if (source.Document.ProjectChoice is { } project)
            Extensions.ProjectChoicePublisher.Commit(instance, database, contracts, connection, transaction,
                source.Document.OperationId, source.Document.SubjectId, project);
        var commit = ExtensionDocumentRows.WriteAccepted(connection, transaction, SecretDocumentFormat.Identity(source.Document),
            source.Document.ExtensionId, source.Document.Name, source.Document.ExpectedRevision, proof.Content, source.Document.Content.Sha256, database.ExtensionAssets,
            recordCommit: false);
        SecretDocumentRows.RecordCommit(connection, transaction, source.Document, commit);
        return commit;
    }
}

[SupportedOSPlatform("windows")]
internal sealed class PreparedDocumentCommit : IDisposable
{
    internal BoundSecretDocument Source { get; }
    internal byte[] Content { get; }
    internal IReadOnlyDictionary<Guid, SecretPayloadLease> Payloads { get; }
    internal List<SecretFieldRetirement> Retirements { get; } = [];

    internal PreparedDocumentCommit(RuntimeInstance instance, ContractReader contracts, PreparedSecretDocument prepared)
    {
        Source = new SecretDocumentFormat(instance, contracts).Read(prepared.Source.Reference);
        Content = new SecretDocumentFormat(instance, contracts).ReadContent(Source.Document);
        Payloads = prepared.Payloads;
        try
        {
            foreach (var change in Source.Document.Secrets)
            {
                if (change.Retirement is { } retirement)
                    Retirements.Add(SecretFieldRetirement.FromDescription(instance, change.OperationId, change.Before.SecretId!.Value, retirement));
            }
        }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        foreach (var retirement in Retirements) retirement.Dispose();
    }
}
