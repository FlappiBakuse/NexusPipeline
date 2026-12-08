using System.Security.Cryptography;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Automation;

public sealed partial class AutomationImportService(RuntimeInstance instance, ContractReader contracts, NexusStateDatabase database,
    InstanceLease instanceLease, ResourceLeaseManager resources, NexusPipeline.Platform.Storage.Recovery.PayloadApplyRoots? payloadRoots)
{
    public AutomationImportPreview Preview(Guid operationId, ReadOnlyMemory<byte> input, IReadOnlyDictionary<Guid, string> selectedRoots, long expectedRevision) =>
        new AutomationImportPreviewer(instance, contracts, database).Preview(operationId, input, selectedRoots, expectedRevision);

    public AutomationImportResult Apply(Guid operationId, string subjectId, ReadOnlyMemory<byte> input,
        IReadOnlyDictionary<Guid, string> selectedRoots, long expectedRevision, string previewDigest,
        IReadOnlyDictionary<Guid, string> selectedAttachmentFiles, CancellationToken cancellationToken)
    {
        instanceLease.VerifyHeld(instance);
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot || input.Length is 0 or > StrictJson.MaximumBytes)
            throw new AutomationDefinitionException("automation_import_request_invalid");
        var ownedInput = input.ToArray();
        var roots = selectedRoots.ToDictionary(value => value.Key, value => value.Value);
        var digest = Convert.ToHexStringLower(SHA256.HashData(ownedInput));
        var operation = Identity(operationId, subjectId, digest, previewDigest, expectedRevision, roots);
        if (Lookup(operation, false) is { } replay) return replay;
        var parsed = new AutomationBundleCodec(contracts).Decode(ownedInput, roots, expectedRevision);
        var claims = parsed.Attachments.Select(value => "blob:" + value.Sha256).Append("automation:definitions")
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(key => new ResourceClaim(key, ResourceClaimMode.Mutation)).Concat(parsed.Definitions.Scripts
                .Where(script => script.ExtensionId is not null).Select(script => new ResourceClaim("extension:" + script.ExtensionId, ResourceClaimMode.Reference)))
            .Distinct().ToArray();
        var admission = instanceLease.PublishExecution(() => resources.TryAcquire(operationId, claims));
        using var lease = admission.Lease ?? throw new AutomationDefinitionException(admission.Denial == ResourceLeaseDenial.Conflict
            ? "automation_resource_conflict" : "automation_host_unavailable");
        if (Lookup(operation, false) is { } accepted) return accepted;
        using var tools = new ImportToolLeases();
        var preview = new AutomationImportPreviewer(instance, contracts, database).Preview(operationId, ownedInput, roots, expectedRevision,
            tools.Held, parsed);
        AutomationImportPreviewer.RequireSamePreview(preview, digest, previewDigest);
        cancellationToken.ThrowIfCancellationRequested();
        using var listings = SpecializedScriptPolicy.HoldAndRequire(instance, database, contracts, payloadRoots, parsed.Definitions.Scripts);
        foreach (var root in preview.Roots)
            if (!Directory.Exists(PathGuard.Resolve(root.Path, root.Path)) || PhysicalObjectIdentity.Read(root.Path) != root.Identity)
                throw new IOException("automation_import_root_changed");
        var selected = selectedAttachmentFiles.ToDictionary(
            item => AutomationTemplateIdentity.AttachmentId(operationId, item.Key, parsed.IsScriptTemplate), item => item.Value);
        AutomationAttachmentFiles.Publish(instance, preview.Bundle.Attachments, selected, cancellationToken);
        var result = new AutomationDefinitionStore(database).CommitImport(operation, preview.Bundle.Definitions, DateTimeOffset.UtcNow,
            preview.Bundle.Attachments);
        return Published(result);
    }

    public AutomationImportResult? ReadAccepted(Guid operationId, string subjectId, ReadOnlyMemory<byte> input,
        IReadOnlyDictionary<Guid, string> selectedRoots, long expectedRevision, string previewDigest)
    {
        instanceLease.VerifyHeld(instance);
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot ||
            input.Length is 0 or > StrictJson.MaximumBytes) throw new AutomationDefinitionException("automation_import_request_invalid");
        var digest = Convert.ToHexStringLower(SHA256.HashData(input.ToArray()));
        return Lookup(Identity(operationId, subjectId, digest, previewDigest, expectedRevision, selectedRoots), false);
    }

    public string PreviewRequestDigest(AutomationImportPreview preview, string subjectId,
        IReadOnlyDictionary<Guid, string> selectedRoots) => Identity(preview.OperationId, subjectId,
            preview.InputDigest, preview.PreviewDigest, preview.ExpectedRevision, selectedRoots).RequestDigest;

    public AutomationImportResult? ReadResult(Guid operationId, string subjectId, string requestDigest)
    {
        instanceLease.VerifyHeld(instance);
        return Lookup(new(operationId, subjectId, requestDigest, "automation.import"), ownedOnly: true);
    }

    private static OperationIdentity Identity(Guid operationId, string subjectId, string inputDigest, string previewDigest,
        long expectedRevision, IReadOnlyDictionary<Guid, string> selectedRoots)
    {
        if (!FileTreePolicy.Digest(inputDigest) || !FileTreePolicy.Digest(previewDigest) || expectedRevision is < 0 or > 9007199254740991 ||
            selectedRoots.Count > 128 || selectedRoots.Any(item => item.Key == Guid.Empty || PhysicalPathPolicy.NormalizeSyntax(item.Value) != item.Value))
            throw new AutomationDefinitionException("automation_import_request_invalid");
        var bytes = BoundedJson.Serialize(new
        {
            inputDigest, PreviewDigest = previewDigest, ExpectedCatalogRevision = expectedRevision,
            selectedRoots = selectedRoots.OrderBy(item => item.Key.ToString("D"), StringComparer.Ordinal)
                .Select(item => new { SourceRootId = item.Key.ToString("D"), Path = item.Value }).ToArray()
        }, null);
        return new(operationId, subjectId, Convert.ToHexStringLower(SHA256.HashData(bytes)), "automation.import");
    }

    private AutomationImportResult? Lookup(OperationIdentity operation, bool ownedOnly)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        if (ownedOnly && OperationRows.ReadOwned(connection, transaction, operation.OperationId, operation.SubjectId) is null) return null;
        if (OperationRows.ReadExisting(connection, transaction, operation) is null) return null;
        return Published(AutomationDefinitionStore.ReadResult(connection, transaction, operation.OperationId));
    }

    internal sealed class ImportToolLeases : IDisposable
    {
        internal List<IDisposable> Held { get; } = [];
        public void Dispose()
        {
            for (var index = Held.Count - 1; index >= 0; index--) Held[index].Dispose();
        }
    }

    private static AutomationImportResult Published(AutomationChangeResult result) =>
        new(result.OperationId, null, AutomationImportState.Published, result.CatalogRevision, "automation_import_published", result.IsNew);
}
