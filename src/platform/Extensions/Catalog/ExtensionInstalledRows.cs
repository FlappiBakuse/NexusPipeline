using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Extensions;

internal sealed record ExtensionInstalledMetadata(string ExtensionId, long Revision, bool IsInstalled,
    ExtensionPackageIdentity Package, Guid JournalId, BlobReference Footprint);

internal static class ExtensionInstalledRows
{
    internal static string[] ReadIds(NexusStateDatabase database, bool installedOnly)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT r.extension_id" + Current +
            (installedOnly ? " AND r.is_installed=1" : "") + " ORDER BY r.extension_id LIMIT 257;";
        using var rows = command.ExecuteReader(); var result = new List<string>();
        while (rows.Read()) result.Add(rows.GetString(0));
        if (result.Count > 256) throw new IOException("extension_runtime_installation_capacity");
        return result.ToArray();
    }

    internal const string Current = " FROM main.extensions r WHERE " +
        "r.revision=(SELECT max(e.revision) FROM main.extensions e WHERE e.extension_id=r.extension_id)";

    internal static HashSet<string> ReadContentDigests(NexusStateDatabase database)
    {
        using var connection = database.Open();
        using var command = DatabaseConnections.Command(connection, null,
            "SELECT r.archive_sha256,r.manifest_sha256" + Current + " AND r.is_installed=1;");
        using var rows = command.ExecuteReader();
        var digests = new HashSet<string>(StringComparer.Ordinal);
        while (rows.Read())
        {
            digests.Add(rows.GetString(0));
            digests.Add(rows.GetString(1));
        }
        return digests;
    }

    internal static ExtensionInstalledMetadata? ReadCurrentMetadata(SqliteConnection connection,
        SqliteTransaction transaction, string extensionId)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = Select + " FROM main.extensions r " + Joins +
            " WHERE r.extension_id=$id ORDER BY r.revision DESC LIMIT 1;";
        command.Parameters.AddWithValue("$id", extensionId);
        using var row = command.ExecuteReader();
        return row.Read() ? Read(row, extensionId) : null;
    }

    internal static ExtensionInstalledMetadata ReadMetadataAt(SqliteConnection connection, SqliteTransaction transaction,
        string extensionId, long revision)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = Select + " FROM main.extensions r " + Joins +
            " WHERE r.extension_id=$id AND r.revision=$revision;";
        command.Parameters.AddWithValue("$id", extensionId); command.Parameters.AddWithValue("$revision", revision);
        using var row = command.ExecuteReader();
        return row.Read() ? Read(row, extensionId) : throw Invalid();
    }

    internal static void RequireExpectedInside(SqliteConnection connection, SqliteTransaction transaction,
        string extensionId, long expectedRevision, BlobReference? expectedFootprint)
    {
        var current = ReadCurrentMetadata(connection, transaction, extensionId);
        if ((current?.Revision ?? 0) != expectedRevision || current?.Footprint != expectedFootprint) throw Invalid();
    }

    internal static void InsertInside(SqliteConnection connection, SqliteTransaction transaction,
        NexusPipeline.Platform.Extensions.ExtensionPayloadSource source,
        NexusPipeline.Platform.Extensions.ExtensionInstalledFootprint footprint, BlobReference reference, bool allowSameVersionRefresh)
    {
        RequireExpectedInside(connection, transaction, source.ExtensionId, source.ExpectedInstalledRevision, source.OriginalFootprint);
        if (footprint.ExtensionId != source.ExtensionId || footprint.JournalId != source.JournalId ||
            footprint.OperationId != source.OperationId || footprint.Revision != checked(source.ExpectedInstalledRevision + 1) ||
            footprint.IsInstalled != (source.Action != NexusPipeline.Platform.Storage.Recovery.PayloadAction.Remove) ||
            reference.RelativePath != "blobs/plans/" + reference.Sha256 + ".json" ||
            reference.SizeBytes is < 1 or > 2097152 || !Digest(reference.Sha256)) throw Invalid();
        var previous = ReadCurrentMetadata(connection, transaction, source.ExtensionId);
        var expectedPackage = source.Package is { } package
            ? new ExtensionPackageIdentity(source.ExtensionId, package.Entry.PackageVersion,
                package.Entry.Kind == "managed-code" ? ExtensionPackageKind.ManagedCode : ExtensionPackageKind.DataSpecialized,
                package.Entry.ArtifactSha256, package.Entry.ManifestSha256)
            : previous?.Package;
        if (expectedPackage is null || footprint.Package != expectedPackage ||
            source.Action == NexusPipeline.Platform.Storage.Recovery.PayloadAction.Upgrade && previous is not { IsInstalled: true } ||
            source.Action == NexusPipeline.Platform.Storage.Recovery.PayloadAction.Remove && previous is not { IsInstalled: true } ||
            source.Action == NexusPipeline.Platform.Storage.Recovery.PayloadAction.Install && previous?.IsInstalled == true ||
            !allowSameVersionRefresh && source.Action == NexusPipeline.Platform.Storage.Recovery.PayloadAction.Upgrade && previous is { } installed &&
                installed.Package.PackageVersion == footprint.Package.PackageVersion &&
                (installed.Package.ArchiveSha256 != footprint.Package.ArchiveSha256 ||
                    installed.Package.ManifestSha256 != footprint.Package.ManifestSha256)) throw Invalid();
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "INSERT INTO main.extensions(extension_id,revision,is_installed," +
            "package_version,package_kind,archive_sha256,manifest_sha256,journal_id,footprint_sha256,footprint_size) " +
            "VALUES($id,$revision,$installed,$version,$kind,$archive,$manifest,$journal,$footprint,$size);";
        command.Parameters.AddWithValue("$id", footprint.ExtensionId);
        command.Parameters.AddWithValue("$revision", footprint.Revision);
        command.Parameters.AddWithValue("$installed", footprint.IsInstalled ? 1 : 0);
        command.Parameters.AddWithValue("$version", footprint.Package.PackageVersion);
        command.Parameters.AddWithValue("$kind", footprint.Package.Kind == ExtensionPackageKind.ManagedCode ? "managed-code" : "data-specialized");
        command.Parameters.AddWithValue("$archive", footprint.Package.ArchiveSha256);
        command.Parameters.AddWithValue("$manifest", footprint.Package.ManifestSha256);
        command.Parameters.AddWithValue("$journal", footprint.JournalId.ToString("D"));
        command.Parameters.AddWithValue("$footprint", reference.Sha256);
        command.Parameters.AddWithValue("$size", reference.SizeBytes);
        if (command.ExecuteNonQuery() != 1) throw Invalid();
    }

    private const string Select = "SELECT r.revision,r.is_installed,r.package_version,r.package_kind,r.archive_sha256," +
        "r.manifest_sha256,r.journal_id,r.footprint_sha256,r.footprint_size,j.operation_kind,j.phase," +
        "o.operation_kind,o.status,o.initial_journal_id ";
    private const string Joins = " LEFT JOIN main.operation_journals j ON j.journal_id=r.journal_id " +
        "LEFT JOIN main.operations o ON o.operation_id=j.operation_id ";

    private static ExtensionInstalledMetadata Read(SqliteDataReader row, string extensionId)
    {
        for (var index = 0; index < 14; index++) if (row.IsDBNull(index)) throw Invalid();
        if (row.GetInt64(0) is < 1 or > 9007199254740991 || row.GetInt64(1) is not (0 or 1) ||
            row.GetString(9) != "extensionApply" || row.GetString(10) != "committed" ||
            row.GetString(11) != "extension.apply" || row.GetString(12) != "completed" ||
            row.GetString(13) != row.GetString(6) || !Guid.TryParseExact(row.GetString(6), "D", out var journal) ||
            journal == Guid.Empty || row.GetInt64(8) is < 1 or > 2097152) throw Invalid();
        var kind = row.GetString(3) switch
        {
            "managed-code" => ExtensionPackageKind.ManagedCode,
            "data-specialized" => ExtensionPackageKind.DataSpecialized,
            _ => throw Invalid()
        };
        var package = new ExtensionPackageIdentity(extensionId, row.GetString(2), kind, row.GetString(4), row.GetString(5));
        if (!Digest(package.ArchiveSha256) || !Digest(package.ManifestSha256) || !Digest(row.GetString(7)) ||
            package.PackageVersion is not { Length: >= 1 and <= 80 } || package.PackageVersion.Any(char.IsControl)) throw Invalid();
        return new(extensionId, row.GetInt64(0), row.GetInt64(1) == 1, package, journal,
            new($"blobs/plans/{row.GetString(7)}.json", row.GetInt64(8), row.GetString(7)));
    }

    private static bool Digest(string value) => value is { Length: 64 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    private static IOException Invalid() => new("extension_installed_metadata_unbound");
}
