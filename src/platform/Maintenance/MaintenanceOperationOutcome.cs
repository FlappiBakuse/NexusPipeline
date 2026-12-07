using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Maintenance;

internal static class MaintenanceOperationOutcome
{
    internal static void ProjectNoEffectInside(SqliteConnection connection, SqliteTransaction transaction, FrozenPayloadApply plan,
        string planDigest, JournalPhase phase, string detail)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT subject_id,operation_kind FROM main.operations WHERE operation_id=$operation;";
        command.Parameters.AddWithValue("$operation", plan.OperationId.ToString("D"));
        string subject;
        using (var operation = command.ExecuteReader())
        {
            if (!operation.Read()) throw Invalid();
            if (operation.GetString(1) != "maintenance.update") return;
            subject = operation.GetString(0);
        }
        var row = MaintenanceOperationRows.ReadOwned(connection, transaction, plan.OperationId, subject) ?? throw Invalid();
        if (plan.Kind != JournalKind.UpdateApply || row.State != HostUpdateState.Starting || row.Plan.Sha256 != planDigest ||
            plan.MaintenanceSource != row.Source || row.InitialJournalId != plan.JournalId ||
            phase is not (JournalPhase.Committed or JournalPhase.Quarantined) || detail is not ("payload_not_executed" or
                "payload_writer_stop_unconfirmed" or "payload_effect_entry_observed" or "payload_prepared_no_effect_unverified") ||
            (phase == JournalPhase.Committed) != (detail == "payload_not_executed")) throw Invalid();
        MaintenanceOperationRows.Finish(connection, transaction, plan.OperationId, plan.JournalId,
            row.HandoffId ?? throw Invalid(), detail, completed: phase == JournalPhase.Committed);
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal static void ProjectRestoredInside(SqliteConnection connection, SqliteTransaction transaction,
        BoundMaintenancePayload bound, JournalDocument document, JournalRecoveryOwnership.MaintenanceStopProof stop,
        RestoredPayloadLease restored)
    {
        stop.RequireInside(connection, transaction, bound.Plan.JournalId);
        restored.Require(bound.Plan, MaintenancePhysicalJournal.Scene(bound.Physical[^1].Record));
        MaintenanceRestorationCodec.RequireRevision(document, bound.Plan, bound.Restoration, bound.Physical.Length);
        var current = NexusPipeline.Platform.Storage.Sqlite.OperationRecoveryStore.ReadJournalInside(connection, transaction, bound.Plan.JournalId);
        var row = MaintenanceOperationRows.ReadOwned(connection, transaction, bound.Plan.OperationId,
            bound.Operation.Identity.SubjectId) ?? throw Invalid();
        if (current.Kind != JournalKind.UpdateApply || current.Phase != JournalPhase.Committed ||
            current.Revision != document.Revision || current.PlanPath != bound.PlanReference.RelativePath ||
            current.PlanDigest != bound.PlanReference.Sha256 || document.Phase != JournalPhase.Committed ||
            bound.Restoration.IsEmpty || bound.Restoration[^1].Record.Stage != "committed" ||
            row != bound.Operation || row.State != HostUpdateState.Starting || row.HandoffId is null ||
            row.InitialJournalId != bound.Plan.JournalId || row.Plan != bound.PlanReference || row.Source != bound.Plan.MaintenanceSource)
            throw Invalid();
        MaintenanceOperationRows.Finish(connection, transaction, bound.Plan.OperationId, bound.Plan.JournalId,
            row.HandoffId.Value, "maintenance_original_restored", completed: true);
    }

    private static IOException Invalid() => new("maintenance_no_effect_outcome_unbound");
}
