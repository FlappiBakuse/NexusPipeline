using NexusPipeline.Platform.Composition;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Automation;

internal sealed class AssetPreparationPublication(RuntimeInstance instance, ContractReader contracts, NexusStateDatabase database)
{
    internal void VerifyDefinitions(FrozenAssetPreparation frozen)
    {
        var bundle = new AssetPreparationAcceptance(instance, contracts, database).ReadDefinitions(frozen.ReadWire());
        var before = new AutomationDefinitionStore(database).Read();
        var definitions = AssetPreparationAcceptance.ReuseTemplateEmulators(before, bundle);
        _ = BoundedJson.Serialize(AutomationEdits.Apply(before, definitions), null);
        var notificationSelections = Notifications.PreparedNotificationSelections.Capture(database);
        notificationSelections.RequireChanges(before, definitions);
    }

    internal AutomationImportResult Close(FrozenAssetPreparation frozen, BlobReference reference, JournalDocument committed, bool cancelled)
    {
        var plan = frozen.ReadWire();
        if (committed.Phase != JournalPhase.Committed || committed.JournalId.ToString("D") != plan.JournalId ||
            committed.PlanDigest != reference.Sha256 || AssetPreparationJournal.HasNoEffects(committed) != cancelled)
            throw new IOException("asset_publication_commit_unbound");
        var acceptance = new AssetPreparationAcceptance(instance, contracts, database);
        var bundle = acceptance.ReadDefinitions(plan);
        using var tools = new AutomationImportService.ImportToolLeases();
        var notificationSelections = Notifications.PreparedNotificationSelections.Capture(database);
        return database.Write((connection, transaction) =>
        {
            var accepted = AssetPreparationAcceptance.ReadAccepted(connection, transaction, Guid.Parse(plan.OperationId), false).Result;
            if (accepted.State is AutomationImportState.Published or AutomationImportState.Cancelled)
            {
                if ((accepted.State == AutomationImportState.Cancelled) != cancelled) throw new IOException("asset_publication_result_conflict");
                return accepted;
            }
            if (accepted.State != AutomationImportState.Accepted) throw new IOException("asset_publication_isolated");
            var snapshot = database.AutomationConfig.Read(connection, transaction);
            var before = snapshot.Catalog;
            var definitions = cancelled ? bundle.Definitions : AssetPreparationAcceptance.ReuseTemplateEmulators(before, bundle);
            var next = cancelled ? before : AutomationEdits.Apply(before, definitions);
            if (!cancelled)
            {
                _ = BoundedJson.Serialize(next, null);
                if (definitions.EmulatorInstances.Any(value => value.Identification.AdbPath is not null))
                {
                    var preview = new AutomationImportPreviewer(instance, contracts, database).Preview(accepted.OperationId, acceptance.ReadInput(plan),
                        AssetPreparationAcceptance.SelectedRoots(plan), plan.ExpectedCatalogRevision, tools.Held, before);
                    AutomationImportPreviewer.RequireSamePreview(preview, plan.Input.Sha256, plan.PreviewDigest);
                }
                notificationSelections.RequireChangesInside(connection, transaction, before, definitions);
                Attach(connection, transaction, plan, definitions);
                database.AutomationConfig.PrepareInside(connection, transaction, snapshot, next);
            }
            var state = cancelled ? AutomationImportState.Cancelled : AutomationImportState.Published;
            var reason = cancelled ? "asset_preparation_not_executed" : "automation_import_published";
            DatabaseConnections.Execute(connection, transaction,
                "UPDATE main.automation_imports SET state=$0,catalog_revision=$1,reason_code=$2 WHERE operation_id=$3 AND state=0;",
                (int)state, next.Revision, reason, accepted.OperationId);
            DatabaseConnections.Execute(connection, transaction, "UPDATE main.operations SET status='completed' WHERE operation_id=$0;", accepted.OperationId);
            var registered = OperationRecoveryStore.ReadInside(connection, transaction, accepted.JournalId ?? throw new IOException("asset_publication_journal_missing"));
            new OperationRecoveryStore(database).AdvanceInside(connection, transaction,
                registered with { Phase = JournalPhase.Committed, Revision = committed.Revision }, registered.Revision,
                cancelled ? new(true, false, false, false) : null, false);
            return new(accepted.OperationId, accepted.JournalId, state, next.Revision, reason, false);
        }, durable: true);
    }

    private static void Attach(SqliteConnection connection, SqliteTransaction transaction, AssetPreparationPlan plan, AutomationChanges definitions)
    {
        if (definitions.Scripts.IsEmpty) throw new IOException("asset_publication_requires_script_owner");
        foreach (var asset in plan.Assets)
        {
            DatabaseConnections.Execute(connection, transaction, "INSERT INTO main.file_payload_catalog VALUES($0,$1,$2) ON CONFLICT(digest) DO NOTHING;",
                asset.Content.Sha256, asset.Content.SizeBytes, asset.Content.RelativePath);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = "SELECT size_bytes,relative_path FROM main.file_payload_catalog WHERE digest=$digest;";
            command.Parameters.AddWithValue("$digest", asset.Content.Sha256);
            using (var reader = command.ExecuteReader())
                if (!reader.Read() || reader.GetInt64(0) != asset.Content.SizeBytes || reader.GetString(1) != asset.Content.RelativePath)
                    throw new IOException("asset_publication_blob_conflict");
            DatabaseConnections.Execute(connection, transaction, "INSERT INTO main.automation_assets VALUES($0,$1,$2,$3);",
                Guid.Parse(asset.AssetId), Guid.Parse(plan.OperationId), asset.PackagePath, asset.Content.Sha256);
            foreach (var script in definitions.Scripts)
                DatabaseConnections.Execute(connection, transaction, "INSERT INTO main.automation_asset_owners VALUES($0,$1);", Guid.Parse(asset.AssetId), script.Id);
        }
    }
}
