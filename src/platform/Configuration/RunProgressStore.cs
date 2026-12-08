using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

internal sealed class RunProgressStore(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
{
    internal RunSyncResult? Lookup(Guid operationId, string subject, Guid sessionId, ConfigurationRunPhase? terminal)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT subject_id,operation_kind,status FROM main.operations WHERE operation_id=$operation;";
        command.Parameters.AddWithValue("$operation", operationId.ToString("D"));
        using (var row = command.ExecuteReader())
        {
            if (!row.Read()) return null;
            if (row.GetString(0) != subject || row.GetString(1) != (terminal.HasValue ? "configuration.run.finish" : "configuration.run.sync") || row.GetString(2) != "completed")
                throw new OperationConflictException();
        }
        var session = ConfigurationRunStore.Required(connection, transaction, sessionId, subject);
        if (terminal.HasValue && (session.Phase != terminal || session.CompletionOperationId != operationId))
            throw new OperationConflictException();
        var (initial, final) = ReadReceipts(connection, transaction, sessionId);
        var receipt = terminal.HasValue ? final : initial;
        if (receipt?.OperationId != operationId) throw new OperationConflictException();
        return Result(session, receipt, false);
    }

    internal RunSyncResult Publish(Guid operationId, string subject, ConfigurationRunProgress sample, ConfigurationRunPhase? terminal,
        SnapshotCompletionProjection? completion)
    {
        if (operationId == Guid.Empty || terminal.HasValue && terminal is not (ConfigurationRunPhase.Completed or ConfigurationRunPhase.Interrupted))
            throw new ArgumentException("configuration_run_progress_identity_invalid");
        var replay = Lookup(operationId, subject, sample.Session.SessionId, terminal);
        if (replay is not null) return replay;
        var batch = sample.Batch;
        if ((batch is null) != (sample.Prepared is null) || sample.Items.Length != sample.Session.Resources.Length ||
            !sample.Items.Select(item => item.Resource).SequenceEqual(sample.Session.Resources) || sample.Items.Any(item =>
                (item.Candidate is not null) != (item.ReasonCode == "configuration_sync_allowed") || item.Saved.Address != item.Resource.Address))
            throw new IOException("configuration_run_progress_unbound");
        using var scene = terminal.HasValue ? new ConfigurationSceneEvidence(instance, database, contracts).Hold(sample.Session.Resources.Select(item =>
            new ConfigurationSceneResource(item.OperationId, item.JournalId, JournalKind.ConfigExchange, item.Address, item.PlanPath, item.PlanDigest)).ToArray(), installed: false) : null;
        var identity = new OperationIdentity(operationId, subject, Digest(sample, terminal), terminal.HasValue ? "configuration.run.finish" : "configuration.run.sync");
        if (sample.Prepared is { } prepared)
        {
            if (prepared.InstanceId != instance.InstanceId || prepared.RuntimeRoot != instance.RuntimeRoot) throw new IOException("configuration_preparation_instance_unbound");
            return prepared.Use((frozen, manifests) => ProfileSnapshotService.Revisions.Identity(operationId, subject, frozen).RequestDigest !=
                ProfileSnapshotService.Revisions.Identity(operationId, subject, batch!).RequestDigest ? throw new IOException("configuration_run_progress_unbound") :
                Commit(identity, sample, terminal, frozen, manifests, completion));
        }
        return Commit(identity, sample, terminal, null, [], completion);
    }

    private RunSyncResult Commit(OperationIdentity operation, ConfigurationRunProgress sample, ConfigurationRunPhase? terminal,
        ConfigurationRevisionBatch? batch, IReadOnlyList<BlobReference> manifests, SnapshotCompletionProjection? completion) => database.Write((connection, transaction) =>
    {
        var accepted = OperationRows.Accept(connection, transaction, operation, DateTimeOffset.UtcNow);
        var session = ConfigurationRunStore.Required(connection, transaction, sample.Session.SessionId, operation.SubjectId);
        if (!accepted.IsNew)
        {
            var (initial, final) = ReadReceipts(connection, transaction, session.SessionId);
            var existing = terminal.HasValue ? final : initial;
            if (existing?.OperationId != operation.OperationId) throw new OperationConflictException();
            return Result(session, existing, false);
        }
        if (completion is not null) SnapshotCompletionCursor.Require(connection, transaction, operation, session, terminal, completion);
        var executed = RunStopEvidence.HasExecutedWriter(connection, transaction, session);
        if (session.Revision != sample.Session.Revision || session.SyncOrdinal != sample.Session.SyncOrdinal ||
            sample.WasExecuted != executed ||
            session.ClosedElapsedMilliseconds != sample.Session.ClosedElapsedMilliseconds || session.PrimaryJobName != sample.Session.PrimaryJobName ||
            terminal.HasValue && sample.ElapsedMilliseconds != session.ClosedElapsedMilliseconds ||
            !terminal.HasValue && session.ClosedElapsedMilliseconds.HasValue ||
            !session.Resources.SequenceEqual(sample.Session.Resources) || session.Phase != sample.Session.Phase ||
            session.Phase is not (ConfigurationRunPhase.Prepared or ConfigurationRunPhase.Running) || session.IsWriterAdmissionClosed != terminal.HasValue ||
            !terminal.HasValue && (session.Phase != ConfigurationRunPhase.Running || sample.ElapsedMilliseconds < 15000 || session.SyncOrdinal != 0))
            throw new ConfigurationException("configuration_run_revision_conflict");
        var binding = ConfigurationRevisionRows.Binding(database, transaction, session.Resources[0].Address.BindingId);
        if (binding.Revision != session.ExpectedBindingRevision) throw new ConfigurationException("configuration_binding_revision_conflict");
        var snapshots = new ConfigurationSnapshotCodec(new(instance, contracts));
        foreach (var item in sample.Items)
        {
            var current = ConfigurationRevisionRows.Current(connection, transaction, item.Resource.Address, snapshots, null)?.Revision;
            if (current is null || current.Revision != item.Resource.CurrentRevision || current.UserId != item.Saved.UserId || current.ScriptId != item.Saved.ScriptId ||
                current.Contract != item.Resource.Contract || current.Tree.Shape != item.Saved.Tree.Shape || !current.Tree.Entries.SequenceEqual(item.Saved.Tree.Entries))
                throw new ConfigurationException("configuration_revision_conflict");
        }
        var published = batch is null ? null : new ProfileSnapshotService.Revisions(instance, database, contracts).PublishInside(connection, transaction, operation.OperationId, batch, manifests, null);
        var items = ImmutableArray.CreateBuilder<RunSyncItem>(sample.Items.Length);
        foreach (var item in sample.Items)
        {
            var address = item.Resource.Address;
            var previous = item.Resource.CurrentRevision;
            var next = published?.Items.SingleOrDefault(value => value.Saved.Address == address)?.Saved.Revision ?? previous;
            items.Add(new(address, previous, next, item.ReasonCode));
            if (DatabaseConnections.Execute(connection, transaction, """
                UPDATE main.configuration_run_resources SET current_revision=$0
                WHERE session_id=$1 AND resource_id=$2 AND current_revision=$3;
                """, next, session.SessionId, address.ResourceId, previous) != 1)
                throw new ConfigurationException("configuration_run_revision_conflict");
        }
        var due = executed && (terminal.HasValue || sample.ElapsedMilliseconds >= 15000);
        var receipt = new RunSyncReceipt(operation.OperationId, sample.ElapsedMilliseconds, due, items.MoveToImmutable());
        using (var command = ConfigurationRunRows.Command(connection, transaction, session.SessionId))
        {
            command.Parameters.AddWithValue("$operation", operation.OperationId.ToString("D"));
            command.CommandText = """
                UPDATE main.configuration_run_sessions SET revision=revision+1,sync_ordinal=sync_ordinal+$due,
                    phase=$phase,completion_operation_id=$completion,
                    initial_sync_json=CASE WHEN $completion IS NULL THEN $receipt ELSE initial_sync_json END,
                    final_sync_json=CASE WHEN $completion IS NOT NULL THEN $receipt ELSE final_sync_json END
                WHERE session_id=$session;
                """;
            command.Parameters.AddWithValue("$due", due ? 1 : 0); command.Parameters.AddWithValue("$phase", (int)(terminal ?? session.Phase));
            command.Parameters.AddWithValue("$completion", terminal.HasValue ? operation.OperationId.ToString("D") : DBNull.Value);
            command.Parameters.AddWithValue("$receipt", JsonSerializer.Serialize(receipt, RuntimeDocumentFile.Json)); command.ExecuteNonQuery();
            if (terminal.HasValue)
            {
                command.CommandText = "UPDATE main.operations SET status='completed' WHERE operation_id IN (SELECT operation_id FROM main.configuration_run_resources WHERE session_id=$session) OR operation_id=$session;";
                command.ExecuteNonQuery();
            }
            command.CommandText = "UPDATE main.operations SET status='completed' WHERE operation_id=$operation;"; command.ExecuteNonQuery();
        }
        return Result(ConfigurationRunStore.Required(connection, transaction, session.SessionId, operation.SubjectId), receipt, true);
    }, durable: batch is not null || terminal.HasValue);

    internal static (RunSyncReceipt? Initial, RunSyncReceipt? Final) ReadReceipts(SqliteConnection connection, SqliteTransaction transaction, Guid session)
    {
        using var command = DatabaseConnections.Command(connection, transaction,
            "SELECT initial_sync_json,final_sync_json FROM main.configuration_run_sessions WHERE session_id=$0;", session.ToString("D"));
        using var row = command.ExecuteReader();
        if (!row.Read()) throw new IOException("configuration_run_progress_result_unbound");
        return (Read(0), Read(1));

        RunSyncReceipt? Read(int column) => row.IsDBNull(column) ? null :
            JsonSerializer.Deserialize<RunSyncReceipt>(row.GetString(column), RuntimeDocumentFile.Json)
            ?? throw new IOException("configuration_run_progress_result_unbound");
    }

    private static RunSyncResult Result(ConfigurationRunStatus session, RunSyncReceipt receipt, bool isNew)
    {
        if (receipt.Items.IsDefaultOrEmpty || !receipt.Items.Select(item => item.Address).SequenceEqual(session.Resources.Select(item => item.Address)))
            throw new IOException("configuration_run_progress_result_unbound");
        return new(receipt.OperationId, session, receipt.Items, isNew);
    }

    private static string Digest(ConfigurationRunProgress sample, ConfigurationRunPhase? terminal) => Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(new
    {
        sample.Session.SessionId, sample.Session.OwnerOperationId, sample.Session.ParentJournalId, sample.Session.StepId,
        sample.Session.Revision, sample.Session.SyncOrdinal, sample.Session.PrimaryJobName, sample.ElapsedMilliseconds, sample.WasExecuted, Terminal = terminal,
        Items = sample.Items.Select(item => new { item.Resource, item.Candidate, item.ReasonCode }).ToArray()
    }, null)));
}

internal sealed record RunSyncReceipt(Guid OperationId, long ElapsedMilliseconds, bool WasSampled, ImmutableArray<RunSyncItem> Items);
