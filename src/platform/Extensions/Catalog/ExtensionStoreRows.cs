using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Operations;
using NexusPipeline.Extensibility.State;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

internal sealed record ExtensionCatalogSaved(ExtensionCatalogIdentity Identity, string KeyId,
    BlobReference Pointer, BlobReference Catalog, BlobReference Signature);

internal static class ExtensionCatalogRows
{
    private const string AcceptedRows = """
        SELECT c.generation_id,c.sequence,c.catalog_sha,c.key_id,c.pointer_sha,c.pointer_size,c.catalog_size,
               c.signature_sha,c.signature_size,o.request_digest,o.operation_kind,o.status,c.first_operation_id
        FROM main.extension_catalog_acceptances c LEFT JOIN main.operations o ON o.operation_id=c.first_operation_id
        WHERE c.format='nexus.store.catalog' AND c.channel=$0
        """;

    internal static ExtensionCatalogSaved? ReadHead(SqliteConnection connection, SqliteTransaction? transaction, ExtensionStoreChannel channel)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            AcceptedRows + " ORDER BY c.sequence DESC LIMIT 1;", Channel(channel));
        using var row = command.ExecuteReader();
        return row.Read() ? Read(row, channel) : null;
    }

    internal static string RequireAcceptedInside(SqliteConnection connection, SqliteTransaction transaction,
        ExtensionCatalogSaved expected)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            AcceptedRows + " AND c.sequence=$1;", Channel(expected.Identity.Channel), expected.Identity.Sequence);
        using var row = command.ExecuteReader();
        if (!row.Read() || Read(row, expected.Identity.Channel) != expected) throw Invalid();
        return row.GetString(12);
    }

    internal static void AcceptInside(SqliteConnection connection, SqliteTransaction transaction,
        ExtensionCatalogSaved candidate, long floor, Guid operationId)
    {
        var current = ReadHead(connection, transaction, candidate.Identity.Channel);
        CatalogSequencePolicy.Require(candidate.Identity, floor,
            current is null ? null : new(current.Identity.Sequence, current.Identity.Sha256));
        if (current?.Identity.Sequence == candidate.Identity.Sequence)
        {
            if (current != candidate) throw Invalid();
            return;
        }
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO main.extension_catalog_acceptances(format,channel,sequence,generation_id,catalog_sha,key_id,
                pointer_sha,pointer_size,catalog_size,signature_sha,signature_size,first_operation_id)
            VALUES('nexus.store.catalog',$0,$1,$2,$3,$4,$5,$6,$7,$8,$9,$10);
            """, Channel(candidate.Identity.Channel), candidate.Identity.Sequence, candidate.Identity.GenerationId,
            candidate.Catalog.Sha256, candidate.KeyId, candidate.Pointer.Sha256, candidate.Pointer.SizeBytes,
            candidate.Catalog.SizeBytes, candidate.Signature.Sha256, candidate.Signature.SizeBytes, operationId);
    }

    private static ExtensionCatalogSaved Read(SqliteDataReader row, ExtensionStoreChannel channel)
    {
        if (row.IsDBNull(0) || !Guid.TryParseExact(row.GetString(0), "D", out var generation) || generation == Guid.Empty) throw Invalid();
        var identity = new ExtensionCatalogIdentity(channel, generation, row.GetInt64(1), row.GetString(2));
        CatalogSequencePolicy.Require(identity, 1, null);
        var saved = new ExtensionCatalogSaved(identity, row.GetString(3), Plan(row.GetString(4), row.GetInt64(5)),
            Plan(identity.Sha256, row.GetInt64(6)), Plan(row.GetString(7), row.GetInt64(8)));
        if (row.IsDBNull(9) || row.GetString(9) != RequestDigest(saved) || row.GetString(10) != "extension.catalog.accept" ||
            row.GetString(11) != "completed") throw Invalid();
        return saved;
    }

    private static BlobReference Plan(string sha, long size)
    {
        if (sha.Length != 64 || sha.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')) ||
            size is < 1 or > 2097152) throw Invalid();
        return new($"blobs/plans/{sha}.json", size, sha);
    }

    internal static string RequestDigest(ExtensionCatalogSaved value) => Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes(Channel(value.Identity.Channel) + "\n" + value.Pointer.Sha256 + "\n" +
            value.Catalog.Sha256 + "\n" + value.Signature.Sha256)));

    internal static string Channel(ExtensionStoreChannel value) => value switch
    { ExtensionStoreChannel.Stable => "stable", ExtensionStoreChannel.Develop => "develop", _ => throw Invalid() };
    private static IOException Invalid() => new("extension_catalog_cache_unbound");
}

internal static class ExtensionDocumentRows
{
    internal const long MaximumRevision = 9007199254740991;

    internal static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    // The caller owns this byte array until the transaction has completed.
    internal sealed class Payload
    {
        internal byte[] Bytes { get; }
        internal string Sha256 { get; }

        internal Payload(byte[] bytes)
        {
            using var parsed = StrictJson.Parse(bytes);
            Bytes = bytes;
            Sha256 = Digest(bytes);
        }
    }

    internal static ExtensionDocument? Read(SqliteConnection connection, SqliteTransaction? transaction,
        string extensionId, string name)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT revision,size_bytes,sha256,content FROM main.extension_documents WHERE extension_id=$extension AND name=$name;";
        command.Parameters.AddWithValue("$extension", extensionId); command.Parameters.AddWithValue("$name", name);
        using var row = command.ExecuteReader();
        if (!row.Read()) return null;
        var revision = row.GetInt64(0); var length = row.GetInt32(1); var digest = row.GetString(2);
        if (revision is < 1 or > MaximumRevision || length is < 1 or > 1048576)
            throw new IOException("extension_document_unrecognized");
        var bytes = (byte[])row.GetValue(3);
        using var parsed = StrictJson.Parse(bytes);
        return new(revision, digest, bytes);
    }

    internal static DocumentCommit? ReadCommit(SqliteConnection connection, SqliteTransaction? transaction,
        Guid operationId, string extensionId, string subject)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT o.subject_id,o.operation_kind,o.status,json_extract(d.receipt_json,'$.extensionId'),json_extract(d.receipt_json,'$.revision'),json_extract(d.receipt_json,'$.sha256') " +
            "FROM main.operations o LEFT JOIN main.operation_deduplication d ON d.operation_id=o.operation_id WHERE o.operation_id=$id;";
        command.Parameters.AddWithValue("$id", operationId.ToString("D"));
        using var row = command.ExecuteReader();
        if (!row.Read() || row.GetString(0) != subject) return null;
        if (row.GetString(1) != "extension.document.write" || row.GetString(2) != "completed" || row.IsDBNull(3) ||
            row.GetString(3) != extensionId) throw new OperationConflictException();
        return new(operationId, row.GetInt64(4), row.GetString(5), false);
    }

    internal static DocumentCommit Write(SqliteConnection connection, SqliteTransaction transaction,
        OperationIdentity identity, string extensionId, string name, long expectedRevision, Payload payload)
    {
        var accepted = OperationRows.Accept(connection, transaction, identity, DateTimeOffset.UtcNow);
        if (!accepted.IsNew) return ReadCommit(connection, transaction, identity.OperationId, extensionId, identity.SubjectId)
            ?? throw new IOException("extension_document_commit_missing");
        return WriteAccepted(connection, transaction, identity, extensionId, name, expectedRevision, payload);
    }

    internal static DocumentCommit WriteAccepted(SqliteConnection connection, SqliteTransaction transaction,
        OperationIdentity identity, string extensionId, string name, long expectedRevision, Payload payload)
    {
        if (OperationRows.ReadExisting(connection, transaction, identity)?.Status != "accepted")
            throw new IOException("extension_document_acceptance_missing");
        var before = Read(connection, transaction, extensionId, name);
        if ((before?.Revision ?? 0) != expectedRevision) throw new InvalidOperationException("extension_document_revision_conflict");
        if (expectedRevision == MaximumRevision) throw new InvalidOperationException("extension_document_revision_exhausted");
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        if (before is null)
        {
            command.CommandText = "SELECT COUNT(*) FROM main.extension_documents WHERE extension_id=$extension;";
            command.Parameters.AddWithValue("$extension", extensionId);
            if (Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) >= 64)
                throw new IOException("extension_document_count_limit");
            command.Parameters.Clear();
        }
        var bytes = payload.Bytes;
        var digest = payload.Sha256;
        var revision = expectedRevision + 1;
        command.CommandText = "INSERT INTO main.extension_documents(extension_id,name,revision,size_bytes,sha256,operation_id,content) " +
            "VALUES($extension,$name,$revision,$size,$sha,$operation,$content) ON CONFLICT(extension_id,name) DO UPDATE SET " +
            "revision=excluded.revision,size_bytes=excluded.size_bytes,sha256=excluded.sha256,operation_id=excluded.operation_id,content=excluded.content;";
        command.Parameters.AddWithValue("$extension", extensionId); command.Parameters.AddWithValue("$name", name);
        command.Parameters.AddWithValue("$revision", revision); command.Parameters.AddWithValue("$size", bytes.Length);
        command.Parameters.AddWithValue("$sha", digest); command.Parameters.AddWithValue("$operation", identity.OperationId.ToString("D"));
        command.Parameters.AddWithValue("$content", bytes);
        command.ExecuteNonQuery();
        DatabaseTransactionContext.DocumentWritten(transaction, extensionId);
        DatabaseConnections.Execute(connection, transaction, "INSERT INTO main.operation_deduplication VALUES($0,$1,$2,$3);",
            identity.SubjectId, identity.OperationId, identity.RequestDigest,
            JsonSerializer.Serialize(new { extensionId, name, revision, sha256 = digest }));
        command.CommandText = "UPDATE main.operations SET status='completed' WHERE operation_id=$operation;";
        command.ExecuteNonQuery();
        return new(identity.OperationId, revision, digest, true);
    }

    internal static OperationIdentity Identity(Guid operationId, string subject, string extensionId,
        string name, long expectedRevision, string digest) => new(operationId, subject,
            Digest(JsonSerializer.SerializeToUtf8Bytes(new { extensionId, name, expectedRevision, sha256 = digest })), "extension.document.write");
}

internal static class ExtensionDataNames
{
    internal static void Require(string name)
    {
        if (name is not { Length: >= 1 and <= 80 } || name.Any(character =>
            character is not (>= 'a' and <= 'z') and not (>= '0' and <= '9') and not '-' and not '.' and not '_'))
            throw new ArgumentException("extension_document_name_invalid");
    }
}

internal static class ExtensionImageRows
{
    internal static IReadOnlyList<ExtensionImageInfo> List(SqliteConnection connection, SqliteTransaction? transaction,
        string extensionId, string documentName)
    {
        using var command = Command(connection, transaction, extensionId);
        command.CommandText = "SELECT i.image_id,i.content_type,i.size_bytes,i.width,i.height FROM main.extension_images i " +
            "JOIN main.extension_documents d ON d.extension_id=i.extension_id JOIN json_each(d.images_json) r ON r.value=i.image_id " +
            "WHERE d.extension_id=$extension AND d.name=$name ORDER BY i.image_id;";
        command.Parameters.AddWithValue("$name", documentName);
        using var rows = command.ExecuteReader(); var result = new List<ExtensionImageInfo>();
        while (rows.Read())
        {
            if (result.Count == 32) throw new IOException("extension_image_inventory_limit");
            var info = new ExtensionImageInfo(rows.GetString(0), rows.GetString(1), rows.GetInt64(2), rows.GetInt32(3), rows.GetInt32(4));
            RequireMetadata(info); result.Add(info);
        }
        return result;
    }

    internal static ExtensionImageContent Read(SqliteConnection connection, SqliteTransaction? transaction,
        string extensionId, string imageId)
    {
        using var command = Command(connection, transaction, extensionId);
        command.CommandText = "SELECT content_type,size_bytes,width,height,content FROM main.extension_images i " +
            "WHERE extension_id=$extension AND image_id=$image AND EXISTS(SELECT 1 FROM main.extension_documents d,json_each(d.images_json) r " +
            "WHERE d.extension_id=i.extension_id AND r.value=i.image_id);";
        command.Parameters.AddWithValue("$image", imageId);
        using var row = command.ExecuteReader();
        if (!row.Read()) throw new IOException("extension_image_unavailable");
        var type = row.GetString(0);
        var bytes = (byte[])row.GetValue(4);
        var info = ExtensionImageBytes.Inspect(type, bytes);
        if (info.Id != imageId || info.Width != row.GetInt32(2) || info.Height != row.GetInt32(3))
            throw new IOException("extension_image_unrecognized");
        return new(info, bytes);
    }

    internal static DocumentCommit Write(SqliteConnection connection, SqliteTransaction transaction,
        OperationIdentity identity, string extensionId, string name, long expectedRevision, ExtensionDocumentRows.Payload json,
        IReadOnlyList<string> images, ExtensionImageContent? addition)
    {
        var commit = ExtensionDocumentRows.Write(connection, transaction, identity, extensionId, name,
            expectedRevision, json);
        if (!commit.IsNew) return commit;
        if (addition is not null) Insert(connection, transaction, identity.OperationId, extensionId, addition);
        foreach (var id in images)
        {
            using var found = DatabaseConnections.Command(connection, transaction,
                "SELECT 1 FROM main.extension_images WHERE extension_id=$0 AND image_id=$1;", extensionId, id);
            if (found.ExecuteScalar() is null) throw new IOException("extension_image_unavailable");
        }
        SetLinks(connection, transaction, extensionId, name, images);
        DatabaseConnections.Execute(connection, transaction, """
            DELETE FROM main.extension_images AS i WHERE extension_id=$0 AND NOT EXISTS(
                SELECT 1 FROM main.extension_documents d,json_each(d.images_json) link
                WHERE d.extension_id=i.extension_id AND link.value=i.image_id);
            """, extensionId);
        using var totals = DatabaseConnections.Command(connection, transaction,
            "SELECT COUNT(*),COALESCE(SUM(size_bytes),0) FROM main.extension_images WHERE extension_id=$0;", extensionId);
        using var row = totals.ExecuteReader();
        if (!row.Read() || row.GetInt64(0) > 32 || row.GetInt64(1) > 268435456)
            throw new IOException("extension_image_inventory_limit");
        return commit;
    }

    internal static void SetLinks(SqliteConnection connection, SqliteTransaction transaction, string extensionId,
        string documentName, IEnumerable<string> ids) => DatabaseConnections.Execute(connection, transaction,
        "UPDATE main.extension_documents SET images_json=$0 WHERE extension_id=$1 AND name=$2;",
        JsonSerializer.Serialize(ids.Order(StringComparer.Ordinal)), extensionId, documentName);

    private static void Insert(SqliteConnection connection, SqliteTransaction transaction,
        Guid operation, string extensionId, ExtensionImageContent addition)
    {
        var info = addition.Info;
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO main.extension_images(extension_id,image_id,content_type,size_bytes,operation_id,width,height,content)
            VALUES($0,$1,$2,$3,$4,$5,$6,$7) ON CONFLICT(extension_id,image_id) DO NOTHING;
            """, extensionId, info.Id, info.ContentType, info.SizeBytes, operation, info.Width, info.Height, addition.Content.ToArray());
    }

    private static void RequireMetadata(ExtensionImageInfo info)
    {
        ExtensionImageBytes.RequireId(info.Id);
        if (info.ContentType is not ("image/png" or "image/jpeg" or "image/webp") || info.SizeBytes is < 1 or > 8388608 ||
            info.Width is < 1 or > 8192 || info.Height is < 1 or > 8192) throw new IOException("extension_image_metadata_unrecognized");
    }

    private static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, string extensionId)
    {
        var command = connection.CreateCommand(); command.Transaction = transaction;
        command.Parameters.AddWithValue("$extension", extensionId); return command;
    }
}

internal sealed record ExtensionInstalledMetadata(string ExtensionId, long Revision, bool IsInstalled,
    ExtensionPackageIdentity Package, Guid InstallOperationId, BlobReference Manifest)
{
    internal byte[] ExecutionReceiptBytes() => RuntimeDocumentFile.Encode(this);
    internal BlobReference ExecutionReceipt
    {
        get
        {
            var bytes = ExecutionReceiptBytes();
            return BlobReference.Plan(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), bytes.Length);
        }
    }
}

internal sealed record ExtensionInstallation(ExtensionInstalledMetadata Metadata, ExtensionCatalogEntry Entry,
    ExtensionCatalogIdentity? Catalog, string? KeyId, string? KeyFingerprint, BlobReference Archive,
    FileTreeSnapshot Files, PhysicalObjectIdentity RootIdentity, byte[] ManifestBytes,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    internal RuntimeExtensionEvidence Open(string root)
    {
        var target = PathGuard.Resolve(root, Metadata.ExtensionId);
        if (!Metadata.IsInstalled || PhysicalObjectIdentity.Read(target) != RootIdentity)
            throw new IOException("extension_files_changed");
        var content = Files.Entries.Where(item => item.Kind == FileObjectKind.File)
            .Select(item => BlobReference.Content(item.Sha256!, item.SizeBytes)).Distinct().ToArray();
        return new(Metadata, target, PhysicalObjectIdentity.Read(root),
            new(Files, PhysicalTreeIdentity.Capture(target, Files), content));
    }
}

internal sealed record RuntimeExtensionEvidence(ExtensionInstalledMetadata Metadata, string TargetPath,
    PhysicalObjectIdentity ParentIdentity, ArchivedFileTree Tree);

internal sealed class ExtensionInstallations(NexusStateDatabase database, ContractReader contracts, PayloadApplyRoots roots)
{
    internal ExtensionInstallation? ReadCurrent(string id) => ExtensionInstalledRows.Read(database, id);

    internal ContractReader Contracts { get; } = contracts;

    internal RuntimeExtensionEvidence? ReadRuntime(string id)
    {
#if NEXUS_FAST_BUILD
        if (ReadFastPayload(id) is { } development)
            return development.Evidence;
#endif
        return ReadCurrent(id) is { Metadata.IsInstalled: true } installed ? installed.Open(roots.ExtensionPayloadRoot) : null;
    }

    internal ExtensionInstalledMetadata? ReadRuntimeMetadata(string id)
    {
#if NEXUS_FAST_BUILD
        if (ReadFastPayload(id) is { } development) return development.Evidence.Metadata;
#endif
        return ReadCurrent(id) is { Metadata.IsInstalled: true } installed ? installed.Metadata : null;
    }

#if NEXUS_FAST_BUILD
    internal FastExtensionPayload? ReadFastPayload(string id) =>
        FastExtensionPayloads.ForApplication(roots.HostPayloadRoot, Contracts).GetValueOrDefault(id);
#endif
}

internal static class ExtensionInstalledRows
{
    internal const string Current = " FROM main.extensions r WHERE 1=1";

    internal static string[] ReadIds(NexusStateDatabase database, bool installedOnly)
    {
        using var connection = database.Open();
        using var command = DatabaseConnections.Command(connection, null,
            "SELECT r.extension_id" + Current + (installedOnly ? " AND r.is_installed=1" : "") + " ORDER BY r.extension_id;");
        using var rows = command.ExecuteReader();
        var result = new List<string>();
        while (rows.Read()) result.Add(rows.GetString(0));
        return result.ToArray();
    }

    internal static HashSet<string> ReadContentDigests(NexusStateDatabase database)
    {
        using var connection = database.Open();
        using var command = DatabaseConnections.Command(connection, null,
            "SELECT archive_sha256,manifest_sha256 FROM main.extensions WHERE is_installed=1;");
        using var rows = command.ExecuteReader();
        var digests = new HashSet<string>(StringComparer.Ordinal);
        while (rows.Read())
        {
            digests.Add(rows.GetString(0));
            digests.Add(rows.GetString(1));
        }
        return digests;
    }

    internal static ExtensionInstallation? Read(NexusStateDatabase database, string id)
    {
        using var connection = database.Open();
        return ReadInside(connection, null, id);
    }

    internal static ExtensionInstalledMetadata? ReadCurrentMetadata(SqliteConnection connection,
        SqliteTransaction transaction, string id)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT revision,is_installed,package_version,package_kind,archive_sha256,manifest_sha256,operation_id,manifest_size " +
            "FROM main.extensions WHERE extension_id=$0;", id);
        using var row = command.ExecuteReader();
        return row.Read() ? Metadata(id, row) : null;
    }

    private static ExtensionInstalledMetadata Metadata(string id, SqliteDataReader row) => new(
        id, row.GetInt64(0), row.GetInt32(1) == 1,
        new(id, row.GetString(2), row.GetString(3) == "managed-code" ? ExtensionPackageKind.ManagedCode : ExtensionPackageKind.DataSpecialized,
            row.GetString(4), row.GetString(5)),
        Guid.ParseExact(row.GetString(6), "D"), BlobReference.Content(row.GetString(5), row.GetInt64(7)));

    private sealed record PackageData(ExtensionCatalogEntry Entry, ExtensionCatalogIdentity? Catalog, string? KeyId,
        string? KeyFingerprint, FileTreeSnapshot Files, PhysicalObjectIdentity RootIdentity, byte[] ManifestBytes,
        DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

    private static ExtensionInstallation? ReadInside(SqliteConnection connection, SqliteTransaction? transaction, string id)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT revision,is_installed,package_version,package_kind,archive_sha256,manifest_sha256,operation_id,manifest_size,package_json " +
            "FROM main.extensions WHERE extension_id=$0;", id);
        using var row = command.ExecuteReader();
        if (!row.Read()) return null;
        var metadata = Metadata(id, row);
        var data = JsonSerializer.Deserialize<PackageData>(row.GetString(8), RuntimeDocumentFile.Json)
            ?? throw new IOException("extension_installation_invalid");
        return new(metadata, data.Entry, data.Catalog, data.KeyId, data.KeyFingerprint,
            BlobReference.Content(data.Entry.ArtifactSha256, data.Entry.ArtifactBytes),
            data.Files, data.RootIdentity, data.ManifestBytes, data.CreatedAt, data.UpdatedAt);
    }

    private static long Count(SqliteConnection connection, SqliteTransaction transaction)
    {
        using var command = DatabaseConnections.Command(connection, transaction, "SELECT count(*) FROM main.extensions WHERE is_installed=1;");
        return (long)command.ExecuteScalar()!;
    }

    internal static void WriteInside(SqliteConnection connection, SqliteTransaction transaction,
        ExtensionInstallation installed, long expectedRevision)
    {
        var row = installed.Metadata;
        var current = ReadCurrentMetadata(connection, transaction, row.ExtensionId);
        if ((current?.Revision ?? 0) != expectedRevision)
            throw new ExtensionApplyException("extension_installed_revision_conflict");
        if (row.IsInstalled && current?.IsInstalled != true && Count(connection, transaction) >= 256)
            throw new ExtensionApplyException("extension_runtime_installation_capacity");
        var data = new PackageData(installed.Entry, installed.Catalog, installed.KeyId, installed.KeyFingerprint,
            installed.Files, installed.RootIdentity, installed.ManifestBytes, installed.CreatedAt, installed.UpdatedAt);
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO main.extensions VALUES($0,$1,$2,$3,$4,$5,$6,$7,$8,$9)
            ON CONFLICT(extension_id) DO UPDATE SET revision=excluded.revision,is_installed=excluded.is_installed,
                package_version=excluded.package_version,package_kind=excluded.package_kind,archive_sha256=excluded.archive_sha256,
                manifest_sha256=excluded.manifest_sha256,operation_id=excluded.operation_id,manifest_size=excluded.manifest_size,
                package_json=excluded.package_json;
            """, row.ExtensionId, row.Revision, row.IsInstalled ? 1 : 0, row.Package.PackageVersion,
            installed.Entry.Kind, row.Package.ArchiveSha256, row.Package.ManifestSha256, row.InstallOperationId,
            row.Manifest.SizeBytes, JsonSerializer.Serialize(data, RuntimeDocumentFile.Json));
    }
}
