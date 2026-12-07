using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Extensions;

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
        if (FastExtensionPayloads.ForApplication(roots.HostPayloadRoot, Contracts).TryGetValue(id, out var development))
            return development.Evidence;
#endif
        return ReadCurrent(id) is { Metadata.IsInstalled: true } installed ? installed.Open(roots.ExtensionPayloadRoot) : null;
    }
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
        using var command = DatabaseConnections.Command(connection, transaction, "SELECT count(*) FROM main.extensions;");
        return (long)command.ExecuteScalar()!;
    }

    internal static void WriteInside(SqliteConnection connection, SqliteTransaction transaction,
        ExtensionInstallation installed, long expectedRevision)
    {
        var row = installed.Metadata;
        if ((ReadCurrentMetadata(connection, transaction, row.ExtensionId)?.Revision ?? 0) != expectedRevision)
            throw new ExtensionApplyException("extension_installed_revision_conflict");
        if (expectedRevision == 0 && Count(connection, transaction) >= 256)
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
