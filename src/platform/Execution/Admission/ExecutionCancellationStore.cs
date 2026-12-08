using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Operations;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed class ExecutionCancellationStore(RuntimeInstance instance, NexusStateDatabase database,
    ContractReader contracts, InstanceLease lease)
{
    internal static OperationIdentity Identity(Guid operationId, string subject, Guid parentJournalId, Guid parentOperationId, Guid runId, Guid attemptId) =>
        DispatchIntentCodec.Identity(operationId, subject, parentJournalId, parentOperationId, runId, attemptId, DispatchIntentCodec.Reason);

    internal OperationAcceptance Cancel(OperationIdentity identity, Guid parentJournalId, DateTimeOffset acceptedAt) =>
        lease.PublishExecution(() => AcceptClose(Read(parentJournalId), identity, acceptedAt, DispatchIntentCodec.Reason));

    internal void Close(Guid parentJournalId, string reason) => lease.PublishExecution(() =>
    {
        if (DispatchIntentCodec.Kind(reason) != "execution.close") throw new ArgumentException("execution_dispatch_reason_unrecognized");
        var state = Read(parentJournalId);
        if (state.Cancellation is not null) return;
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = DatabaseConnections.Command(connection, null,
            "SELECT subject_id FROM main.operations WHERE operation_id=$0;", state.Journal.OperationId.ToString("D"));
        var subject = command.ExecuteScalar() as string ?? throw new IOException("execution_writer_operation_unbound");
        var identity = DispatchIntentCodec.Identity(Guid.NewGuid(), subject, parentJournalId, state.Journal.OperationId,
            Guid.Parse(state.Attempt.RunId), Guid.Parse(state.Attempt.AttemptId), reason);
        _ = AcceptClose(state, identity, DateTimeOffset.UtcNow, reason);
    });

    private AttemptWriterState Read(Guid parentJournalId)
    {
        lease.VerifyHeld(instance);
        return AttemptWriterState.Read(instance, database, contracts, parentJournalId);
    }

    private OperationAcceptance AcceptClose(AttemptWriterState state, OperationIdentity identity, DateTimeOffset acceptedAt, string reason)
    {
        var parent = state.Journal;
        var runId = Guid.Parse(state.Attempt.RunId);
        var attemptId = Guid.Parse(state.Attempt.AttemptId);
        if (identity != DispatchIntentCodec.Identity(identity.OperationId, identity.SubjectId, parent.JournalId, parent.OperationId, runId, attemptId, reason))
            throw new OperationConflictException();
        return database.Write((connection, transaction) =>
        {
            var existing = OperationRows.ReadExisting(connection, transaction, identity);
            if (existing is not null)
            {
                if (state.Cancellation?.Identity != identity) throw new OperationConflictException();
                return existing;
            }
            AttemptWriterState.RequireCursor(connection, transaction, parent, state.Gate.State, true);
            if (parent.Phase is not (JournalPhase.Prepared or JournalPhase.Applying) || state.Latest.Revision != parent.Revision ||
                state.Gate.State == EffectGateState.Sealed)
                throw new IOException("execution_cancel_parent_unavailable");
            if (OperationRows.ReadOwned(connection, transaction, parent.OperationId, identity.SubjectId)?.Status != "accepted")
                throw new OperationConflictException();
            ExecutionCancellationRows.RequireDispatchOpen(connection, transaction, parent.JournalId);
            if (state.Latest.Root.GetProperty("participants").EnumerateArray().Any(item => item.GetProperty("participantId").GetGuid() == identity.OperationId))
                throw new OperationConflictException();

            var accepted = OperationRows.Accept(connection, transaction, identity, acceptedAt);
            DatabaseConnections.Execute(connection, transaction,
                "UPDATE main.operations SET status='completed', initial_journal_id=$0 WHERE operation_id=$1;",
                parent.JournalId.ToString("D"), identity.OperationId.ToString("D"));
            var close = new DispatchCloseIntent(DispatchIntentCodec.Format, 1, parent.OperationId, parent.JournalId, parent.PlanDigest,
                runId, attemptId, identity.OperationId, identity.SubjectId, reason);
            var document = JsonNode.Parse(state.Latest.Export())!.AsObject();
            document["revision"] = parent.Revision + 1;
            document["updatedAt"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'");
            document["participants"]!.AsArray().Add(DispatchIntentCodec.Participant(close, state.Total.Steps[0].ScriptId));
            new OperationStateStore(instance, contracts).Append(parent.JournalId, parent.Revision, JsonSerializer.SerializeToUtf8Bytes(document), null, false);
            new OperationRecoveryStore(database).AdvanceInside(connection, transaction, parent with { Revision = parent.Revision + 1 },
                parent.Revision, null, false);
            return accepted with { Status = "completed" };
        }, true);
    }

    internal static void VerifyTargets(NexusStateDatabase database)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        ExecutionCancellationRows.RequireRecognizedTargets(connection, transaction, null);
    }
}

internal sealed record ExecutionCancellationIntent(OperationIdentity Identity, string Status, string ReasonCode);

internal static class ExecutionCancellationRows
{
    internal static void RequireDispatchOpen(SqliteConnection connection, SqliteTransaction transaction, Guid parentJournalId)
    {
        RequireRecognizedTargets(connection, transaction, parentJournalId);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.operations c JOIN main.operation_journals j ON j.journal_id=c.initial_journal_id " +
            "WHERE j.journal_id=$parent AND c.operation_id<>j.operation_id);";
        command.Parameters.AddWithValue("$parent", parentJournalId.ToString("D"));
        if ((long)command.ExecuteScalar()! != 0) throw new IOException("execution_dispatch_closed");
    }

    internal static ExecutionCancellationIntent? Read(SqliteConnection connection, SqliteTransaction transaction, RegisteredJournal parent, RunAttemptPlan plan)
    {
        RequireRecognizedTargets(connection, transaction, parent.JournalId);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT c.operation_id,c.subject_id,c.request_digest,c.operation_kind,c.status,p.subject_id,p.operation_kind,p.initial_journal_id " +
            "FROM main.operations c JOIN main.operation_journals j ON j.journal_id=c.initial_journal_id JOIN main.operations p ON p.operation_id=j.operation_id " +
            "WHERE j.journal_id=$parent AND c.operation_id<>j.operation_id AND c.operation_kind<>'execution.retry.cancel' LIMIT 2;";
        command.Parameters.AddWithValue("$parent", parent.JournalId.ToString("D"));
        using var row = command.ExecuteReader();
        if (!row.Read()) return null;
        var options = new[] { DispatchIntentCodec.Reason, DispatchIntentCodec.CompletionReason, DispatchIntentCodec.InterruptionReason,
                DispatchIntentCodec.BudgetReason, DispatchIntentCodec.TargetReason }
            .Select(reason => new ExecutionCancellationIntent(DispatchIntentCodec.Identity(Guid.Parse(row.GetString(0)), row.GetString(1),
                parent.JournalId, parent.OperationId, Guid.Parse(plan.RunId), Guid.Parse(plan.AttemptId), reason), row.GetString(4), reason))
            .Where(item => item.Identity.RequestDigest == row.GetString(2) && item.Identity.Kind == row.GetString(3)).ToArray();
        if (options.Length != 1) throw new IOException("execution_cancel_operation_unbound");
        var result = options[0]; var identity = result.Identity;
        if (row.GetString(5) != identity.SubjectId ||
            row.GetString(6) != "execution.start" || row.IsDBNull(7) || row.GetString(7) != parent.JournalId.ToString("D") || row.Read())
            throw new IOException("execution_cancel_operation_unbound");
        return result;
    }

    internal static ExecutionCancellationIntent? Verify(NexusStateDatabase database, RegisteredJournal parent, RunAttemptPlan plan, ExecutionPlan total,
        JsonElement latest, JsonElement projected)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var row = VerifyInside(connection, transaction, parent, plan, total, latest, projected);
        transaction.Commit(); return row;
    }

    internal static ExecutionCancellationIntent? VerifyInside(SqliteConnection connection, SqliteTransaction transaction,
        RegisteredJournal parent, RunAttemptPlan plan, ExecutionPlan total, JsonElement latest, JsonElement projected)
    {
        var row = Read(connection, transaction, parent, plan);
        var physical = DispatchIntentCodec.Read(latest, total);
        var indexed = DispatchIntentCodec.Read(projected, total);
        if (physical != indexed ||
            (physical is null ? row is not null : row?.Status != "completed" || !Matches(row.Identity, physical)))
            throw new IOException("execution_cancel_projection_unbound");
        return row;
    }

    private static bool Matches(OperationIdentity identity, DispatchCloseIntent item) => identity ==
        DispatchIntentCodec.Identity(item.CancellationOperationId, item.SubjectId, item.ParentJournalId, item.ParentOperationId, item.RunId, item.AttemptId, item.ReasonCode);

    internal static void RequireRecognizedTargets(SqliteConnection connection, SqliteTransaction transaction, Guid? parentJournalId)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        if (parentJournalId is not null)
        {
            command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.operations WHERE operation_kind IN ('execution.cancel','execution.close') AND initial_journal_id IS NULL);";
            if ((long)command.ExecuteScalar()! != 0) throw new IOException("execution_cancel_operation_unbound");
        }
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM main.operations c LEFT JOIN main.operation_journals j ON j.journal_id=c.initial_journal_id " +
            "LEFT JOIN main.operations p ON p.operation_id=j.operation_id WHERE " +
            (parentJournalId is null ? "" : "c.initial_journal_id=$parent AND ") +
            "c.operation_kind IN ('execution.cancel','execution.close') AND " +
            "(j.journal_id IS NULL OR j.operation_kind<>'runAttempt' OR c.operation_id=j.operation_id OR p.operation_id IS NULL " +
            "OR p.operation_kind<>'execution.start' OR p.initial_journal_id IS NOT j.journal_id OR c.subject_id<>p.subject_id));";
        if (parentJournalId is { } parent) command.Parameters.AddWithValue("$parent", parent.ToString("D"));
        if ((long)command.ExecuteScalar()! != 0) throw new IOException("execution_cancel_operation_unbound");
    }
}

internal sealed record DispatchCloseIntent(string Format, int Version, Guid ParentOperationId, Guid ParentJournalId,
    string ParentPlanDigest, Guid RunId, Guid AttemptId, Guid CancellationOperationId, string SubjectId, string ReasonCode);

internal static class DispatchIntentCodec
{
    internal const string Format = "nexus.execution.dispatch-close";
    internal const string OperationKind = "execution.cancel";
    internal const string Reason = "execution_cancel_requested";
    internal const string CompletionReason = "execution_completion_requested";
    internal const string InterruptionReason = "host_interrupted";
    internal const string BudgetReason = "execution_total_budget_exhausted";
    internal const string TargetReason = "execution_target_readiness_unverified";
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    internal static OperationIdentity Identity(Guid operationId, string subject, Guid parentJournalId, Guid parentOperationId, Guid runId, Guid attemptId,
        string reasonCode)
    {
        if (parentJournalId == Guid.Empty || parentOperationId == Guid.Empty || runId == Guid.Empty || attemptId == Guid.Empty || operationId == parentOperationId)
            throw new ArgumentException("execution_cancel_identity_invalid");
        var kind = Kind(reasonCode);
        var bytes = BoundedJson.Serialize(new { operationKind = kind, parentJournalId = parentJournalId.ToString("D"), parentOperationId = parentOperationId.ToString("D"),
            runId = runId.ToString("D"), attemptId = attemptId.ToString("D"), subject, reasonCode }, null);
        return new(operationId, subject, Convert.ToHexStringLower(SHA256.HashData(bytes)), kind);
    }

    internal static string Kind(string reason) => reason switch
    {
        Reason => OperationKind,
        CompletionReason or InterruptionReason or BudgetReason or TargetReason => "execution.close",
        _ => throw new ArgumentException("execution_dispatch_reason_unrecognized")
    };

    internal static bool IsParticipant(JsonElement participant)
    {
        if (!ExecutionParticipantText.MatchesFormat(participant, Format)) return false;
        _ = Decode(participant); return true;
    }

    internal static DispatchCloseIntent? Read(AttemptJournalView journal, ExecutionPlan total)
    {
        DispatchCloseIntent? result = null;
        foreach (var participant in journal.Participants)
        {
            if (!ExecutionParticipantText.MatchesFormat(participant, Format)) continue;
            var item = Decode(participant);
            if (result is not null || item.ParentOperationId != journal.Root.GetProperty("operationId").GetGuid() ||
                item.ParentJournalId != journal.Root.GetProperty("journalId").GetGuid() || item.ParentPlanDigest != journal.Root.GetProperty("planDigest").GetString() ||
                item.RunId != journal.Root.GetProperty("runId").GetGuid() || item.AttemptId != journal.Root.GetProperty("attemptId").GetGuid() ||
                participant.GetProperty("resourceKey").GetString() != "automation:" + total.Steps[0].ScriptId) throw Invalid();
            result = item;
        }
        return result;
    }

    internal static JsonObject Participant(DispatchCloseIntent item, string scriptId) => new()
    {
        ["participantId"] = item.CancellationOperationId.ToString("D"), ["kind"] = "database", ["resourceKey"] = "automation:" + scriptId,
        ["identity"] = JsonSerializer.SerializeToNode(item, Options)
    };

    private static DispatchCloseIntent Decode(JsonElement participant)
    {
        var identity = participant.GetProperty("identity");
        var item = StrictJson.DecodeExact<DispatchCloseIntent>(identity, Options) ?? throw Invalid();
        if (item.Format != Format || item.Version != 1 ||
            item.ParentOperationId == Guid.Empty || item.ParentJournalId == Guid.Empty || item.RunId == Guid.Empty || item.AttemptId == Guid.Empty ||
            item.CancellationOperationId == Guid.Empty || item.CancellationOperationId == item.ParentOperationId ||
            !FileTreePolicy.Digest(item.ParentPlanDigest) || item.ReasonCode is not (Reason or CompletionReason or InterruptionReason or BudgetReason or TargetReason) ||
            string.IsNullOrWhiteSpace(item.SubjectId) || item.SubjectId.Length > 256 ||
            participant.GetProperty("participantId").GetGuid() != item.CancellationOperationId || participant.GetProperty("kind").GetString() != "database") throw Invalid();
        return item;
    }

    private static JsonException Invalid() => new("execution_dispatch_close_intent_unrecognized");
}
