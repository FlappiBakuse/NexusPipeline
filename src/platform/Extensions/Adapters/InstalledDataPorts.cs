using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Extensibility.Secrets;
using NexusPipeline.Extensibility.State;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Extensions;

[SupportedOSPlatform("windows")]
internal sealed class InstalledDocumentPort(NexusStateDatabase database, ResourceLeaseManager resources,
    InstalledExtensionConsumption consumption, string extensionId, bool allowed) : IExtensionDocuments
{
    private void RequireName(string name)
    {
        if (!allowed) throw new UnauthorizedAccessException("extension_instance_data_not_declared");
        ExtensionDataNames.Require(name);
    }

    public async ValueTask<ExtensionDocument?> ReadAsync(string name, CancellationToken cancellationToken)
    {
        RequireName(name); cancellationToken.ThrowIfCancellationRequested();
        using var use = await consumption.BeginAsync(cancellationToken).ConfigureAwait(false);
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        var result = ExtensionDocumentRows.Read(connection, null, extensionId, name);
        use.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    public ValueTask<DocumentCommit> WriteAsync(Guid operationId, string name, long expectedRevision,
        ReadOnlyMemory<byte> json, CancellationToken cancellationToken)
    {
        RequireName(name);
        if (operationId == Guid.Empty || expectedRevision is < 0 or > ExtensionDocumentRows.MaximumRevision || json.Length is < 1 or > 1048576)
            throw new ArgumentException("extension_document_write_invalid");
        cancellationToken.ThrowIfCancellationRequested();
        var bytes = json.ToArray();
        try
        {
            using var parsed = StrictJson.Parse(bytes);
            using var use = consumption.Begin();
            var identity = ExtensionDocumentRows.Identity(operationId, consumption.SubjectId, extensionId, name,
                expectedRevision, ExtensionDocumentRows.Digest(bytes));
            var admission = resources.TryAcquire(operationId, [new("extension-data:" + extensionId, ResourceClaimMode.Mutation)]);
            using var mutation = admission.Lease ?? throw new IOException("extension_document_resource_unavailable");
            var result = database.Write((connection, transaction) =>
            {
                use.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested();
                return ExtensionDocumentRows.Write(connection, transaction, identity, extensionId, name,
                    expectedRevision, bytes, ExtensionDocumentRows.Digest(bytes));
            }, durable: true);
            return ValueTask.FromResult(result);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public ValueTask<DocumentCommit?> ReadCommitAsync(Guid operationId, CancellationToken cancellationToken)
    {
        if (!allowed) throw new UnauthorizedAccessException("extension_instance_data_not_declared");
        if (operationId == Guid.Empty) throw new ArgumentException("extension_document_operation_invalid");
        cancellationToken.ThrowIfCancellationRequested();
        using var use = consumption.Begin();
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        var result = ExtensionDocumentRows.ReadCommit(connection, null, operationId, extensionId, consumption.SubjectId);
        use.RequireCurrent(); return ValueTask.FromResult(result);
    }
}

[SupportedOSPlatform("windows")]
internal sealed class InstalledImagePort(NexusStateDatabase database, ResourceLeaseManager resources,
    InstalledExtensionConsumption consumption, string extensionId, bool allowed) : IExtensionImages
{
    private void Require()
    { if (!allowed) throw new UnauthorizedAccessException("extension_instance_data_not_declared"); }

    public ValueTask<IReadOnlyList<ExtensionImageInfo>> ListAsync(string documentName, CancellationToken cancellationToken)
    {
        Require(); ExtensionDataNames.Require(documentName); cancellationToken.ThrowIfCancellationRequested();
        using var use = consumption.Begin();
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        _ = ExtensionDocumentRows.Read(connection, null, extensionId, documentName);
        var result = ExtensionImageRows.List(connection, null, extensionId, documentName);
        use.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(result);
    }

    public ValueTask<ExtensionImageContent> ReadAsync(string imageId, CancellationToken cancellationToken)
    {
        Require(); ExtensionImageBytes.RequireId(imageId); cancellationToken.ThrowIfCancellationRequested();
        using var use = consumption.Begin();
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        var result = ExtensionImageRows.Read(connection, null, extensionId, imageId);
        use.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested(); return ValueTask.FromResult(result);
    }

    public ValueTask<DocumentCommit> WriteAsync(Guid operationId, string documentName, long expectedRevision,
        ReadOnlyMemory<byte> json, IReadOnlyList<string> imageIds, ExtensionImageInput? addition,
        CancellationToken cancellationToken)
    {
        Require(); ExtensionDataNames.Require(documentName); cancellationToken.ThrowIfCancellationRequested();
        if (operationId == Guid.Empty || expectedRevision is < 0 or > ExtensionDocumentRows.MaximumRevision ||
            json.Length is < 1 or > 1048576 || imageIds.Count > 32)
            throw new ArgumentException("extension_image_write_invalid");
        var ids = imageIds.ToArray();
        foreach (var id in ids) ExtensionImageBytes.RequireId(id);
        if (ids.Distinct(StringComparer.Ordinal).Count() != ids.Length) throw new ArgumentException("extension_image_duplicate_reference");
        Array.Sort(ids, StringComparer.Ordinal);
        var bytes = json.ToArray(); var imageBytes = addition?.Content.ToArray();
        try
        {
            using var parsed = StrictJson.Parse(bytes);
            var image = imageBytes is null ? null : new ExtensionImageContent(
                ExtensionImageBytes.Inspect(addition!.ContentType, imageBytes), imageBytes);
            if (image is not null && !ids.Contains(image.Info.Id, StringComparer.Ordinal))
                throw new ArgumentException("extension_image_addition_unreferenced");
            using var use = consumption.Begin();
            var digest = ExtensionDocumentRows.Digest(JsonSerializer.SerializeToUtf8Bytes(new
            {
                extensionId, name = documentName, expectedRevision, sha256 = ExtensionDocumentRows.Digest(bytes),
                images = ids, addition = image?.Info
            }));
            var identity = new OperationIdentity(operationId, consumption.SubjectId, digest, "extension.document.write");
            var admission = resources.TryAcquire(operationId, [new("extension-data:" + extensionId, ResourceClaimMode.Mutation)]);
            using var mutation = admission.Lease ?? throw new IOException("extension_document_resource_unavailable");
            var result = database.Write((connection, transaction) =>
            {
                use.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested();
                return ExtensionImageRows.Write(connection, transaction, identity, extensionId, documentName,
                    expectedRevision, bytes, ids, image);
            }, durable: true);
            return ValueTask.FromResult(result);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (imageBytes is not null) CryptographicOperations.ZeroMemory(imageBytes);
        }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class InstalledSecretDocuments(InstalledExtensionConsumption consumption, SecretDocumentService service,
    ExtensionSecretPort secrets, string extensionId, bool allowed) : ISecretDocuments
{
    public async ValueTask<DocumentCommit> WriteAsync(Guid operationId, string name, long expectedRevision, ReadOnlyMemory<byte> json,
        IReadOnlyList<DocumentSecretEdit> changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var materials = new List<SecretDocumentEdit>(); byte[]? bytes = null;
        try
        {
            Require(name);
            if (changes.Count > 32 || json.Length is < 1 or > 1048576) throw new ArgumentException("secret_document_request_invalid");
            using var use = await consumption.BeginAsync(cancellationToken).ConfigureAwait(false);
            foreach (var edit in changes)
            {
                if (edit is null || edit.Change is null) throw new ArgumentException("secret_document_edit_invalid");
                _ = secrets.Authorize(edit.SubjectId, edit.Field, SecretAccessKind.Write);
                var disposition = edit.Change.Kind switch
                {
                    SecretChangeKind.Keep => SecretDisposition.Keep,
                    SecretChangeKind.Set => SecretDisposition.Set,
                    SecretChangeKind.Clear => SecretDisposition.Clear,
                    _ => throw new ArgumentException("secret_document_edit_invalid")
                };
                SecretValue? value = null;
                if (disposition == SecretDisposition.Set) edit.Change.UseValue(text => value = new SecretValue(text));
                materials.Add(new(edit.SubjectId, edit.Field, edit.ExpectedRevision, disposition, value));
            }
            bytes = json.ToArray();
            return await service.WriteAsync(operationId, consumption.SubjectId, extensionId, name, expectedRevision, bytes, materials,
                () =>
                {
                    use.RequireCurrent();
                    foreach (var edit in changes) _ = secrets.Authorize(edit.SubjectId, edit.Field, SecretAccessKind.Write);
                }, cancellationToken, consumption.Work?.Activity, null).ConfigureAwait(false);
        }
        finally
        {
            foreach (var material in materials) material.Value?.Dispose();
            foreach (var edit in changes) edit?.Change?.Dispose();
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    public async ValueTask<DocumentCommit?> ReadCommitAsync(Guid operationId, CancellationToken cancellationToken)
    {
        if (!allowed) throw new UnauthorizedAccessException("extension_instance_data_not_declared");
        if (operationId == Guid.Empty) throw new ArgumentException("extension_document_operation_invalid");
        using var use = await consumption.BeginAsync(cancellationToken).ConfigureAwait(false);
        var result = service.ReadCommit(operationId, extensionId, consumption.SubjectId);
        use.RequireCurrent(); cancellationToken.ThrowIfCancellationRequested(); return result;
    }

    private void Require(string name)
    {
        if (!allowed) throw new UnauthorizedAccessException("extension_instance_data_not_declared");
        ExtensionDataNames.Require(name);
    }
}
