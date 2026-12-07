using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Execution;

internal static class CompletionActionStartup
{
    internal static void VerifyReadOnly(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
    {
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot)
            throw new IOException("completion_instance_unbound");
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = DatabaseConnections.Command(connection, null, "SELECT operation_id,snapshot_json FROM completion_actions;");
        using var rows = command.ExecuteReader();
        while (rows.Read()) _ = Decode(rows.GetString(0), rows.GetString(1));
    }

    internal static HashSet<Guid> Recover(NexusStateDatabase database, InstanceLease lease, RecoveryIndex recovery)
    {
        var snapshots = new List<CompletionActionSnapshot>();
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
        using (var command = DatabaseConnections.Command(connection, null, "SELECT operation_id,snapshot_json FROM completion_actions;"))
        using (var rows = command.ExecuteReader())
            while (rows.Read()) snapshots.Add(Decode(rows.GetString(0), rows.GetString(1)));

        var seen = new HashSet<Guid>();
        var holds = new List<RecoveryResourceHold>();
        foreach (var original in snapshots)
        {
            var snapshot = original.Phase switch
            {
                CompletionEffectPhase.Countdown => original with { Phase = CompletionEffectPhase.Cancelled, ReasonCode = "completion_owner_restarted" },
                CompletionEffectPhase.Entered => original with { Phase = CompletionEffectPhase.Unknown, ReasonCode = "completion_owner_restarted" },
                _ => original
            };
            if (snapshot != original) Save(database, lease, snapshot, insert: false);
            if (snapshot.Phase == CompletionEffectPhase.Unknown)
                holds.Add(new(snapshot.OperationId, "completion:state", "completion_native_outcome_unknown"));
            foreach (var intent in snapshot.Frozen.Intents) seen.Add(intent.RunId);
        }
        recovery.UpdateResourceHolds(RecoveryHoldOwner.CompletionActions, holds);
        return seen;
    }

    internal static CompletionActionSnapshot? Read(NexusStateDatabase database, Guid operationId)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = DatabaseConnections.Command(connection, null,
            "SELECT snapshot_json FROM completion_actions WHERE operation_id=$0;", operationId.ToString("D"));
        return command.ExecuteScalar() is string json ? Decode(operationId.ToString("D"), json) : null;
    }

    internal static void Save(NexusStateDatabase database, InstanceLease lease, CompletionActionSnapshot snapshot, bool insert)
    {
        var id = snapshot.OperationId.ToString("D");
        var json = Encoding.UTF8.GetString(BoundedJson.Serialize(snapshot, RuntimeDocumentFile.Json));
        lease.PublishExecution(() => database.Write((connection, transaction) =>
        {
            if (insert)
            {
                var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));
                var operation = new OperationIdentity(snapshot.OperationId, snapshot.SubjectId, digest, "execution.completion");
                if (!OperationRows.Accept(connection, transaction, operation, snapshot.AcceptedAtUtc).IsNew)
                    throw new IOException("completion_operation_exists");
                DatabaseConnections.Execute(connection, transaction, "INSERT INTO completion_actions VALUES($0,$1);", id, json);
                return true;
            }
            if (DatabaseConnections.Execute(connection, transaction, "UPDATE completion_actions SET snapshot_json=$1 WHERE operation_id=$0;", id, json) != 1)
                throw new IOException("completion_operation_missing");
            if (snapshot.Phase is CompletionEffectPhase.Accepted or CompletionEffectPhase.Cancelled or CompletionEffectPhase.Failed or CompletionEffectPhase.Unknown)
                DatabaseConnections.Execute(connection, transaction, "UPDATE operations SET status='completed' WHERE operation_id=$0;", id);
            return true;
        }, durable: snapshot.Phase == CompletionEffectPhase.Entered));
    }

    private static CompletionActionSnapshot Decode(string id, string json)
    {
        var value = JsonSerializer.Deserialize<CompletionActionSnapshot>(json, RuntimeDocumentFile.Json);
        if (value is null || value.OperationId == Guid.Empty || value.OperationId.ToString("D") != id ||
            value.SubjectId != CompletionActionService.HostSubject || value.Frozen is null ||
            value.Phase is CompletionEffectPhase.Prepared or CompletionEffectPhase.Cancelling ||
            value.Frozen.Action == AutomationCompletionAction.None || value.AcceptedAtUtc <= DateTimeOffset.UnixEpoch ||
            value.NotBeforeUtc - value.AcceptedAtUtc != (value.Frozen.Action == AutomationCompletionAction.Exit ? TimeSpan.Zero : TimeSpan.FromSeconds(60)))
            throw new IOException("completion_metadata_unbound");
        if (CompletionActionPolicy.Combine(value.Frozen.Intents).Action != value.Frozen.Action)
            throw new IOException("completion_metadata_unbound");
        return value;
    }
}
