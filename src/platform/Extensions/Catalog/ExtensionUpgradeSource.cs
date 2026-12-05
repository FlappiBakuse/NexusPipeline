using NexusPipeline.Core.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage;
using System.Globalization;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Extensions;

internal static class ExtensionUpgradeSource
{
    // Versions admitted by the release schema have canonical numeric components.
    internal static bool IsNewer(string candidate, string installed)
    {
        var left = candidate.Split(['.', '-']);
        var right = installed.Split(['.', '-']);
        for (var index = 0; index < 3; index++)
        {
            var order = NumberOrder(left[index], right[index]);
            if (order != 0) return order > 0;
        }
        if (left.Length == 3 || right.Length == 3) return left.Length < right.Length;
        var stage = StringComparer.Ordinal.Compare(left[3], right[3]);
        return stage != 0 ? stage > 0 : NumberOrder(left[4], right[4]) > 0;

        static int NumberOrder(string first, string second) => first.Length != second.Length
            ? first.Length.CompareTo(second.Length) : StringComparer.Ordinal.Compare(first, second);
    }

    internal static bool AllowsSameVersion(ExtensionStoreChannel? candidate, ExtensionStoreChannel? original) =>
        candidate == ExtensionStoreChannel.Develop || original == ExtensionStoreChannel.Develop;

    internal static bool AllowsSameVersion(RuntimeInstance instance, ContractReader contracts, PayloadApplyRoots roots,
        ExtensionPayloadSource source)
    {
        if (source.Action != PayloadAction.Upgrade || source.Package is null) return false;
        var previous = new InstalledFootprintCodec(instance, roots, contracts)
            .ReadMetadata(source.OriginalFootprint ?? throw new IOException("extension_original_source_required"));
        if (previous.ExtensionId != source.ExtensionId || previous.Revision != source.ExpectedInstalledRevision || !previous.IsInstalled)
            throw new IOException("extension_original_source_unbound");
        var original = new PayloadSourceCodec(instance, contracts).ReadMetadata(previous.Source, null);
        if (original.JournalId != previous.JournalId || original.ExtensionId != previous.ExtensionId || original.Package is null)
            throw new IOException("extension_original_source_unbound");
        return AllowsSameVersion(source.Package.Catalog?.Identity.Channel, original.Package.Catalog?.Identity.Channel);
    }
}

internal static class ExtensionListingMetadata
{
    internal static ExtensionMetadata? Read(NexusStateDatabase database, BoundExtensionInstallation installation,
        ExtensionMetadata? metadata)
    {
        if (metadata is null) return null;
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT MIN(o.created_at),MAX(o.created_at),MAX(r.revision) " +
            "FROM main.extension_installation_revisions r JOIN main.operation_journals j ON j.journal_id=r.journal_id " +
            "JOIN main.operations o ON o.operation_id=j.operation_id " +
            "WHERE r.extension_id=$id AND r.revision<=$revision AND r.is_installed=1 " +
            "AND j.operation_kind='extensionApply' AND j.phase='committed' " +
            "AND o.operation_kind='extension.apply' AND o.status='completed' AND o.initial_journal_id=j.journal_id;";
        command.Parameters.AddWithValue("$id", installation.Metadata.ExtensionId);
        command.Parameters.AddWithValue("$revision", installation.Metadata.Revision);
        using var row = command.ExecuteReader();
        if (!row.Read() || row.IsDBNull(0) || row.IsDBNull(1) || row.IsDBNull(2) ||
            row.GetInt64(2) != installation.Metadata.Revision) throw new IOException("extension_listing_dates_unbound");
        var created = DateTimeOffset.Parse(row.GetString(0), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        var updated = DateTimeOffset.Parse(row.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        if (created.Offset != TimeSpan.Zero || updated.Offset != TimeSpan.Zero || created > updated)
            throw new IOException("extension_listing_dates_unbound");
        return metadata with { CreatedAt = created, UpdatedAt = updated };
    }
}
