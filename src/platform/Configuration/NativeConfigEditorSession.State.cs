using NexusPipeline.Platform.Composition;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Configuration;

public sealed partial class NativeConfigEditorSession
{
    private const string DraftBeginKind = "configuration.edit.begin-draft";
    private sealed record EditResult(ConfigurationEditStatus Status, string? SourceDigest);

    private static OperationIdentity BeginIdentity(Guid operationId, string subject, ConfigurationEditRequest request) =>
        new(operationId, subject, Digest(ConfigurationEditPolicy.Freeze(request)),
            request.DraftBinding is null ? "configuration.edit.begin" : DraftBeginKind);
    private static OperationIdentity SaveIdentity(Guid operationId, string subject, ConfigurationEditCompletion completion) =>
        new(operationId, subject, Digest(ConfigurationEditPolicy.Freeze(completion)), "configuration.edit.save");
    private static OperationIdentity CancelIdentity(Guid operationId, string subject, ConfigurationEditCancel cancel)
    {
        if (cancel is null) throw new ConfigurationException("configuration_edit_session_invalid");
        ConfigurationEditPolicy.ValidateSession(cancel.SessionId, cancel.ExpectedSessionRevision);
        return new(operationId, subject, Digest(cancel), "configuration.edit.cancel");
    }

    private EditResult? ReadEdit(Guid sessionId, string subject)
    {
        if (_sessions.TryGetValue(sessionId, out var state) && state.LiveResult is { } active)
        {
            if (state.Subject != subject) throw new OperationConflictException();
            return active;
        }
        using var connection = _database.Open();
        return ReadResult(connection, null, sessionId, subject);
    }

    private ConfigurationEditStatus? LookupBegin(OperationIdentity operation, ConfigurationEditRequest request)
    {
        RequireIdentity(operation, BeginIdentity(operation.OperationId, operation.SubjectId, request));
        using var connection = _database.Open();
        if (OperationRows.ReadExisting(connection, null, operation) is null) return null;
        return ReadEdit(operation.OperationId, operation.SubjectId)?.Status ??
            throw new ConfigurationException("configuration_editor_open_interrupted");
    }

    private ConfigurationEditStatus RegisterEdit(Session state, OperationIdentity operation, ConfigurationEditRequest request, IReadOnlyList<PreparedConfigurationPlan> plans,
        DateTimeOffset acceptedAt)
    {
        var resources = request.Targets.Select((target, index) => new ConfigurationEditResource(target.Address, target.ExpectedRevision,
        target.Contract, plans[index].Plan.JournalId, plans[index].Reference.RelativePath, plans[index].Reference.Sha256)).ToImmutableArray();
        RequireIdentity(operation, BeginIdentity(operation.OperationId, operation.SubjectId, request));
        _database.Write((connection, transaction) =>
        {
            if (!OperationRows.Accept(connection, transaction, operation, acceptedAt).IsNew)
                throw new OperationConflictException();
            var address = resources[0].Address;
            var scriptId = RequireEditBinding(connection, transaction, request, address.BindingId);
            for (var index = 0; index < resources.Length; index++)
            {
                var resource = resources[index];
                var saved = ConfigurationRevisionRows.Current(connection, transaction, resource.Address, new RuntimePayloadStore(_instance, _contracts), null)?.Revision;
                if ((saved?.Revision ?? 0) != resource.ExpectedRevision) throw new ConfigurationException("configuration_revision_conflict");
                if (saved is not null) ConfigurationRevisionPolicy.RequireCurrentContract(saved, resource.Contract);
                var physical = plans[index].Plan.PhysicalClaims;
                var logical = new[] { "automation:definitions", $"configuration:script:{scriptId:D}", ProfileSnapshotService.Revisions.ResourceKey(resource.Address) };
                var keys = logical.Concat(physical.Select(item => item.ResourceKey)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                var journal = new RegisteredJournal(resource.JournalId, operation.OperationId, JournalKind.ConfigEdit, JournalPhase.Prepared, 1,
                    resource.PlanPath, resource.PlanDigest, keys);
                OperationRecoveryStore.RegisterInside(connection, transaction, journal, ConfigurationFileEffects.Create(resource.JournalId, resource.PlanDigest), JournalWriterRegistration.CurrentWriter, default);
                JournalResourceClaims.Insert(connection, transaction, resource.JournalId, keys.Select(key => new ResourceClaim(key,
                    physical.FirstOrDefault(item => item.ResourceKey == key)?.Mode ??
                    (key == "automation:definitions" ? ResourceClaimMode.Reference : ResourceClaimMode.Mutation))).ToArray());
            }
            return true;
        }, false);
        var status = new ConfigurationEditStatus(operation.OperationId, 1, ConfigurationEditPhase.Prepared,
            request.ExpectedBindingRevision, resources, null, false) { IsDraft = request.DraftBinding is not null };
        state.Subject = operation.SubjectId;
        state.Request = request;
        state.LiveResult = new(status, request.SourceRequestDigest);
        return status;
    }

    private Guid RequireEditBinding(SqliteConnection connection, SqliteTransaction transaction, ConfigurationEditRequest request, Guid id)
    {
        if (request.DraftBinding is not { } draft)
        {
            var binding = ConfigurationRevisionRows.Binding(_database, transaction, id);
            if (binding.Revision != request.ExpectedBindingRevision) throw new ConfigurationException("configuration_binding_revision_conflict");
            return binding.ScriptId;
        }
        DraftBindingOwner.Resolve(_database.AutomationConfig.Read(connection, transaction).Catalog, id, draft);
        return draft.ScriptId;
    }

    private ConfigurationEditStatus MarkEditing(Session state, ConfigurationEditStatus session)
    {
        RequireOpen(session, 1, ConfigurationEditPhase.Prepared);
        using var connection = _database.Open();
        using var transaction = DatabaseConnections.BeginRead(connection);
        RequireBaseline(connection, transaction, session);
        RequireJournalPhase(connection, transaction, session, JournalPhase.Applied);
        transaction.Commit();
        var editing = session with { Revision = 2, Phase = ConfigurationEditPhase.Editing };
        state.LiveResult = new(editing, state.LiveResult!.SourceDigest);
        return editing with { IsNew = true };
    }

    private ConfigurationBatchResult? LookupSave(OperationIdentity operation, ConfigurationEditCompletion completion)
    {
        completion = ConfigurationEditPolicy.Freeze(completion);
        RequireIdentity(operation, SaveIdentity(operation.OperationId, operation.SubjectId, completion));
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        if (OperationRows.ReadExisting(connection, transaction, operation) is null) return null;
        RequireTerminal(Required(connection, transaction, completion.SessionId, operation.SubjectId), operation.OperationId, ConfigurationEditPhase.Saved);
        return _editProfiles.ReadResult(connection, transaction, operation.OperationId, completion.Batch);
    }

    private ConfigurationBatchResult SaveEdit(OperationIdentity operation, ConfigurationEditCompletion completion, DateTimeOffset acceptedAt)
    {
        completion = ConfigurationEditPolicy.Freeze(completion);
        var replay = LookupSave(operation, completion);
        if (replay is not null) return replay;
        var session = Required(completion.SessionId, operation.SubjectId);
        ConfigurationEditPolicy.RequireCompletion(session, completion);
        using var prepared = _editProfiles.Prepare(completion.Batch);
        var result = prepared.Use((batch, manifests) => _database.Write((connection, transaction) =>
        {
            if (!OperationRows.Accept(connection, transaction, operation, acceptedAt).IsNew)
            {
                RequireTerminal(Required(connection, transaction, session.SessionId, operation.SubjectId), operation.OperationId, ConfigurationEditPhase.Saved);
                return _editProfiles.ReadResult(connection, transaction, operation.OperationId, batch);
            }
            ConfigurationEditPolicy.RequireCompletion(session, completion);
            RequireJournalPhase(connection, transaction, session, JournalPhase.Committed);
            var saved = _editProfiles.PublishInside(connection, transaction, operation.OperationId, batch, manifests, null);
            WriteEditResult(connection, transaction, session, ConfigurationEditPhase.Saved, operation.OperationId);
            CompleteOperation(connection, transaction, operation.OperationId);
            return saved;
        }, durable: true));
        ClearLiveStatus(session.SessionId);
        return result;
    }

    internal static string ProjectedDigest(Guid sessionId, long revision, string? confirmedCandidateId) =>
        Digest(new { sessionId, revision, confirmedCandidateId });

    private ConfigurationEditStatus? ReadResumed(Guid sessionId, Guid nextId, string subject, long revision)
    {
        var prior = ReadEdit(sessionId, subject)?.Status;
        var next = ReadEdit(nextId, subject);
        if (prior is null || next is null || next.Status.Phase == ConfigurationEditPhase.Prepared) return null;
        if (prior.Phase != ConfigurationEditPhase.Cancelled || prior.Revision != revision + 1 ||
            next.Status.IsDraft != prior.IsDraft || next.Status.ExpectedBindingRevision != prior.ExpectedBindingRevision ||
            !next.Status.Resources.Select(item => item.Address).SequenceEqual(prior.Resources.Select(item => item.Address)) ||
            next.SourceDigest != ProjectedDigest(sessionId, revision, nextId.ToString("D")))
            throw new OperationConflictException();
        return next.Status;
    }

    private ConfigurationBatchResult? LookupProjectedSave(OperationIdentity operation, Guid sessionId)
    {
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        if (OperationRows.ReadExisting(connection, transaction, operation) is null) return null;
        RequireTerminal(Required(connection, transaction, sessionId, operation.SubjectId), operation.OperationId, ConfigurationEditPhase.Saved);
        return _editProfiles.ReadResult(connection, transaction, operation.OperationId);
    }

    private ConfigurationBatchResult PublishProjected(OperationIdentity operation, ConfigurationEditCompletion captured,
        ConfigurationRevisionBatch publication, DateTimeOffset acceptedAt)
    {
        var session = Required(captured.SessionId, operation.SubjectId);
        ConfigurationEditPolicy.RequireCompletion(session, captured);
        var bindingId = session.Resources[0].Address.BindingId;
        if (publication.Changes.Any(change => change.Address.BindingId != bindingId ||
            change.ExpectedBindingRevision != session.ExpectedBindingRevision ||
            change.Address.ResourceId.StartsWith("$editor:", StringComparison.Ordinal)) ||
            publication.Changes.Count(change => change.Address.ResourceId == BindingConfigurationSource.ResourceId) != 1)
            throw new ConfigurationException("configuration_edit_resources_changed");
        using var prepared = _editProfiles.Prepare(publication);
        var result = prepared.Use((batch, manifests) => _database.Write((connection, transaction) =>
        {
            if (!OperationRows.Accept(connection, transaction, operation, acceptedAt).IsNew)
            {
                RequireTerminal(Required(connection, transaction, session.SessionId, operation.SubjectId), operation.OperationId, ConfigurationEditPhase.Saved);
                return _editProfiles.ReadResult(connection, transaction, operation.OperationId, batch);
            }
            ConfigurationEditPolicy.RequireCompletion(session, captured);
            RequireBaseline(connection, transaction, session);
            RequireJournalPhase(connection, transaction, session, JournalPhase.Committed);
            var saved = _editProfiles.PublishInside(connection, transaction, operation.OperationId, batch, manifests, null);
            WriteEditResult(connection, transaction, session, ConfigurationEditPhase.Saved, operation.OperationId);
            CompleteOperation(connection, transaction, operation.OperationId);
            return saved;
        }, durable: true));
        ClearLiveStatus(session.SessionId);
        return result;
    }

    private ConfigurationEditStatus? LookupCancel(OperationIdentity operation, ConfigurationEditCancel cancel)
    {
        RequireIdentity(operation, CancelIdentity(operation.OperationId, operation.SubjectId, cancel));
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        if (OperationRows.ReadExisting(connection, transaction, operation) is null) return null;
        var session = Required(connection, transaction, cancel.SessionId, operation.SubjectId);
        RequireTerminal(session, operation.OperationId, ConfigurationEditPhase.Cancelled);
        return session;
    }

    private ConfigurationEditStatus CancelEdit(OperationIdentity operation, ConfigurationEditCancel cancel, DateTimeOffset acceptedAt)
    {
        var replay = LookupCancel(operation, cancel);
        if (replay is not null) return replay;
        var session = Required(cancel.SessionId, operation.SubjectId);
        RequireOpen(session, cancel.ExpectedSessionRevision, default);
        var cancelled = _database.Write((connection, transaction) =>
        {
            if (!OperationRows.Accept(connection, transaction, operation, acceptedAt).IsNew)
            {
                var original = Required(connection, transaction, session.SessionId, operation.SubjectId);
                RequireTerminal(original, operation.OperationId, ConfigurationEditPhase.Cancelled);
                return original;
            }
            RequireOpen(session, cancel.ExpectedSessionRevision, default);
            RequireJournalPhase(connection, transaction, session, JournalPhase.Committed);
            var result = WriteEditResult(connection, transaction, session, ConfigurationEditPhase.Cancelled, operation.OperationId);
            CompleteOperation(connection, transaction, operation.OperationId);
            return result with { IsNew = true };
        }, false);
        ClearLiveStatus(session.SessionId);
        return cancelled;
    }

    internal static void RequireOpen(ConfigurationEditStatus session, long expectedRevision, ConfigurationEditPhase? phase)
    {
        if (session.Revision != expectedRevision || session.Phase is ConfigurationEditPhase.Saved or ConfigurationEditPhase.Cancelled ||
            phase.HasValue && session.Phase != phase.Value) throw new ConfigurationException("configuration_edit_revision_conflict");
    }

    private void RequireBaseline(SqliteConnection connection, SqliteTransaction transaction, ConfigurationEditStatus session)
    {
        var bindingId = session.Resources[0].Address.BindingId;
        if (session.IsDraft)
        {
            if (_database.AutomationConfig.FindBinding(bindingId, transaction) is not null) throw new ConfigurationException("configuration_draft_binding_changed");
        }
        else if (ConfigurationRevisionRows.Binding(_database, transaction, bindingId).Revision != session.ExpectedBindingRevision)
            throw new ConfigurationException("configuration_binding_revision_conflict");
        foreach (var resource in session.Resources)
        {
            var saved = ConfigurationRevisionRows.Current(connection, transaction, resource.Address, new RuntimePayloadStore(_instance, _contracts), null)?.Revision;
            if ((saved?.Revision ?? 0) != resource.ExpectedRevision) throw new ConfigurationException("configuration_revision_conflict");
            if (saved is not null) ConfigurationRevisionPolicy.RequireCurrentContract(saved, resource.Contract);
        }
    }

    private static void RequireJournalPhase(SqliteConnection connection, SqliteTransaction transaction,
        ConfigurationEditStatus session, JournalPhase phase)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT journal_id,plan_path,plan_digest FROM main.operation_journals
            WHERE operation_id=$0 AND operation_kind='configEdit' AND phase=$1;
            """, session.SessionId.ToString("D"), phase.ToString().ToLowerInvariant());
        using var rows = command.ExecuteReader();
        var journals = new HashSet<(Guid Id, string Path, string Digest)>();
        while (rows.Read()) journals.Add((rows.GetGuid(0), rows.GetString(1), rows.GetString(2)));
        if (journals.Count != session.Resources.Length || session.Resources.Any(resource =>
                !journals.Contains((resource.JournalId, resource.PlanPath, resource.PlanDigest))))
            throw new ConfigurationException("configuration_edit_restoration_required");
    }

    private static void RequireTerminal(ConfigurationEditStatus session, Guid operationId, ConfigurationEditPhase phase)
    {
        if (session.Phase != phase || session.CompletionOperationId != operationId) throw new IOException("configuration_edit_result_unrecognized");
    }

    private static ConfigurationEditStatus Required(SqliteConnection connection, SqliteTransaction transaction, Guid sessionId, string subject) =>
        ReadTerminalEdit(connection, transaction, sessionId, subject) ?? throw new IOException("configuration_edit_missing");

    internal static ConfigurationEditStatus? ReadTerminalEdit(SqliteConnection connection, SqliteTransaction? transaction, Guid sessionId, string subject) =>
        ReadResult(connection, transaction, sessionId, subject)?.Status;
    private static string Digest<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(value, null)));
    private static void RequireIdentity(OperationIdentity operation, OperationIdentity expected)
    { if (operation != expected) throw new OperationConflictException(); }
    private static void CompleteOperation(SqliteConnection connection, SqliteTransaction transaction, Guid operationId)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "UPDATE main.operations SET status='completed' WHERE operation_id=$operation;";
        command.Parameters.AddWithValue("$operation", operationId.ToString("D")); command.ExecuteNonQuery();
    }

    private void ClearLiveStatus(Guid sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var state)) state.LiveResult = null;
    }

    private static EditResult? ReadResult(SqliteConnection connection, SqliteTransaction? transaction, Guid sessionId, string subject)
    {
        using var query = DatabaseConnections.Command(connection, transaction, """
            SELECT subject,receipt_json FROM main.operation_deduplication
            WHERE operation_id=$0 AND EXISTS (SELECT 1 FROM main.operations o
                WHERE o.operation_id=$0 AND o.operation_kind IN ('configuration.edit.begin','configuration.edit.begin-draft'));
            """, sessionId.ToString("D"));
        using var row = query.ExecuteReader();
        if (!row.Read()) return null;
        if (row.GetString(0) != subject) throw new OperationConflictException();
        var result = JsonSerializer.Deserialize<EditResult>(row.GetString(1), RuntimeDocumentFile.Json);
        if (result?.Status.SessionId != sessionId || result.Status.Phase is not (ConfigurationEditPhase.Saved or ConfigurationEditPhase.Cancelled))
            throw new IOException("configuration_edit_result_unrecognized");
        return result;
    }

    private ConfigurationEditStatus WriteEditResult(SqliteConnection connection, SqliteTransaction transaction,
        ConfigurationEditStatus session, ConfigurationEditPhase phase, Guid operationId)
    {
        var result = session with { Revision = session.Revision + 1, Phase = phase, CompletionOperationId = operationId, IsNew = false };
        var receipt = new EditResult(result, _sessions.GetValueOrDefault(session.SessionId)?.LiveResult?.SourceDigest);
        if (DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO main.operation_deduplication(subject,operation_id,request_digest,receipt_json)
            SELECT subject_id,operation_id,request_digest,$1 FROM main.operations WHERE operation_id=$0;
            """, session.SessionId, JsonSerializer.Serialize(receipt, RuntimeDocumentFile.Json)) != 1)
            throw new IOException("configuration_edit_result_unbound");
        CompleteOperation(connection, transaction, session.SessionId);
        return result;
    }
}
