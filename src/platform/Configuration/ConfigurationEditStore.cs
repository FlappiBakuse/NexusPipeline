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

public sealed class ConfigurationEditStore
{
    internal const string DraftBeginKind = "configuration.edit.begin-draft";
    private readonly NexusStateDatabase _database;
    private readonly ConfigurationSnapshotCodec _snapshots;
    private readonly ProfileSnapshotService.Revisions _batches;

    public ConfigurationEditStore(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
    {
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot)
            throw new IOException("configuration_store_instance_unbound");
        _database = database;
        _snapshots = new(new(instance, contracts)); _batches = new(instance, database, contracts);
    }

    public static OperationIdentity BeginIdentity(Guid operationId, string subject, ConfigurationEditRequest request) =>
        new(operationId, subject, Digest(ConfigurationEditPolicy.Freeze(request)),
            request.DraftBinding is null ? "configuration.edit.begin" : DraftBeginKind);
    public static OperationIdentity SaveIdentity(Guid operationId, string subject, ConfigurationEditCompletion completion) =>
        new(operationId, subject, Digest(ConfigurationEditPolicy.Freeze(completion)), "configuration.edit.save");
    public static OperationIdentity CancelIdentity(Guid operationId, string subject, ConfigurationEditCancel cancel)
    {
        if (cancel is null) throw new ConfigurationException("configuration_edit_session_invalid");
        ConfigurationEditPolicy.ValidateSession(cancel.SessionId, cancel.ExpectedSessionRevision);
        return new(operationId, subject, Digest(cancel), "configuration.edit.cancel");
    }

    public ConfigurationEditStatus? Read(Guid sessionId, string subject)
    {
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        return ConfigurationEditRows.Read(connection, transaction, sessionId, subject);
    }

    internal ConfigurationEditStatus? ReadActiveBinding(Guid bindingId, string subject)
    {
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT s.session_id FROM main.configuration_edit_sessions s JOIN main.operations o " +
            "ON o.operation_id=s.session_id WHERE s.binding_id=$binding AND s.phase=1 AND o.subject_id=$subject;";
        command.Parameters.AddWithValue("$binding", bindingId.ToString("D"));
        command.Parameters.AddWithValue("$subject", subject);
        return command.ExecuteScalar() is string id ? ConfigurationEditRows.Read(connection, transaction, Guid.Parse(id), subject) : null;
    }

    public ConfigurationEditStatus? ReadAcceptedSource(Guid sessionId, string subject, string sourceDigest, DraftBindingIdentity? draft)
    {
        if (!FileTreePolicy.Digest(sourceDigest)) throw new ConfigurationException("configuration_source_request_invalid");
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var status = ConfigurationEditRows.Read(connection, transaction, sessionId, subject);
        if (status is null) return null;
        if (status.IsDraft != (draft is not null)) throw new OperationConflictException();
        using var command = ConfigurationEditRows.Command(connection, transaction, sessionId);
        command.CommandText = "SELECT source_request_digest FROM main.configuration_edit_sessions WHERE session_id=$session;";
        if (command.ExecuteScalar() is not string saved || saved != sourceDigest) throw new OperationConflictException();
        return status;
    }

    public ConfigurationEditStatus? LookupBegin(OperationIdentity operation, ConfigurationEditRequest request)
    {
        Require(operation, BeginIdentity(operation.OperationId, operation.SubjectId, request));
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        return OperationRows.ReadExisting(connection, transaction, operation) is null ? null : Required(connection, transaction, operation.OperationId, operation.SubjectId);
    }

    public ConfigurationEditStatus Begin(OperationIdentity operation, ConfigurationEditRequest request, IReadOnlyList<PreparedConfigurationPlan> plans,
        DateTimeOffset acceptedAt)
    {
        var resources = request.Targets.Select((target, index) => new ConfigurationEditResource(target.Address, target.ExpectedRevision,
        target.Contract, plans[index].Plan.JournalId, plans[index].Reference.RelativePath, plans[index].Reference.Sha256)).ToImmutableArray();
        Require(operation, BeginIdentity(operation.OperationId, operation.SubjectId, request));
        return _database.Write((connection, transaction) =>
        {
            if (!OperationRows.Accept(connection, transaction, operation, acceptedAt).IsNew)
                return Required(connection, transaction, operation.OperationId, operation.SubjectId);
            var address = resources[0].Address;
            var scriptId = RequireEditBinding(connection, transaction, request, address.BindingId);
            using (var pending = ConfigurationRevisionRows.KeyCommand(connection, transaction, resources[0].Address))
            {
                pending.CommandText = "SELECT EXISTS(SELECT 1 FROM main.configuration_edit_sessions WHERE binding_id=$binding AND phase IN (0,1));";
                if ((long)pending.ExecuteScalar()! != 0) throw new ConfigurationException("configuration_edit_already_open");
            }
            for (var index = 0; index < resources.Length; index++)
            {
                var resource = resources[index];
                var saved = ConfigurationRevisionRows.Current(connection, transaction, resource.Address, _snapshots, null)?.Revision;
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
            ConfigurationEditRows.Insert(connection, transaction, operation.OperationId, request, resources);
            return Required(connection, transaction, operation.OperationId, operation.SubjectId) with { IsNew = true };
        }, false);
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

    public ConfigurationEditStatus MarkEditing(Guid sessionId, string subject, long expectedRevision)
    {
        ConfigurationEditPolicy.ValidateSession(sessionId, expectedRevision);
        var session = Read(sessionId, subject) ?? throw new ConfigurationException("configuration_edit_missing");
        RequireOpen(session, expectedRevision, ConfigurationEditPhase.Prepared);
        return _database.Write((connection, transaction) =>
        {
            session = Required(connection, transaction, sessionId, subject);
            RequireOpen(session, expectedRevision, ConfigurationEditPhase.Prepared);
            RequireBaseline(connection, transaction, session);
            RequireJournalPhase(connection, transaction, session, JournalPhase.Applied);
            ConfigurationEditRows.Advance(connection, transaction, session, ConfigurationEditPhase.Editing, default);
            CompleteOperation(connection, transaction, sessionId);
            return Required(connection, transaction, sessionId, subject) with { IsNew = true };
        }, false);
    }

    public ConfigurationBatchResult? LookupSave(OperationIdentity operation, ConfigurationEditCompletion completion)
    {
        completion = ConfigurationEditPolicy.Freeze(completion);
        Require(operation, SaveIdentity(operation.OperationId, operation.SubjectId, completion));
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        if (OperationRows.ReadExisting(connection, transaction, operation) is null) return null;
        RequireTerminal(Required(connection, transaction, completion.SessionId, operation.SubjectId), operation.OperationId, ConfigurationEditPhase.Saved);
        return _batches.ReadResult(connection, transaction, operation.OperationId, completion.Batch);
    }

    public ConfigurationBatchResult Save(OperationIdentity operation, ConfigurationEditCompletion completion, DateTimeOffset acceptedAt)
    {
        completion = ConfigurationEditPolicy.Freeze(completion);
        var replay = LookupSave(operation, completion);
        if (replay is not null) return replay;
        var session = Read(completion.SessionId, operation.SubjectId) ?? throw new ConfigurationException("configuration_edit_missing");
        ConfigurationEditPolicy.RequireCompletion(session, completion);
        using var prepared = _batches.Prepare(completion.Batch);
        return prepared.Use((batch, manifests) => _database.Write((connection, transaction) =>
        {
            if (!OperationRows.Accept(connection, transaction, operation, acceptedAt).IsNew)
            {
                RequireTerminal(Required(connection, transaction, session.SessionId, operation.SubjectId), operation.OperationId, ConfigurationEditPhase.Saved);
                return _batches.ReadResult(connection, transaction, operation.OperationId, batch);
            }
            session = Required(connection, transaction, session.SessionId, operation.SubjectId);
            ConfigurationEditPolicy.RequireCompletion(session, completion);
            RequireJournalPhase(connection, transaction, session, JournalPhase.Committed);
            var saved = _batches.PublishInside(connection, transaction, operation.OperationId, batch, manifests, null);
            ConfigurationEditRows.Advance(connection, transaction, session, ConfigurationEditPhase.Saved, operation.OperationId);
            CompleteOperation(connection, transaction, operation.OperationId);
            return saved;
        }, durable: true));
    }

    internal static string ProjectedDigest(Guid sessionId, long revision, string? confirmedCandidateId) =>
        Digest(new { sessionId, revision, confirmedCandidateId });

    internal ConfigurationEditStatus? ReadResumed(Guid sessionId, Guid nextId, string subject, long revision)
    {
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var prior = ConfigurationEditRows.Read(connection, transaction, sessionId, subject);
        var next = ConfigurationEditRows.Read(connection, transaction, nextId, subject);
        if (prior is null || next is null || next.Phase == ConfigurationEditPhase.Prepared) return null;
        using var command = ConfigurationEditRows.Command(connection, transaction, nextId);
        command.CommandText = "SELECT source_request_digest FROM main.configuration_edit_sessions WHERE session_id=$session;";
        if (prior.Phase != ConfigurationEditPhase.Cancelled || prior.Revision != revision + 1 ||
            next.IsDraft != prior.IsDraft || next.ExpectedBindingRevision != prior.ExpectedBindingRevision ||
            !next.Resources.Select(item => item.Address).SequenceEqual(prior.Resources.Select(item => item.Address)) ||
            command.ExecuteScalar() as string != ProjectedDigest(sessionId, revision, nextId.ToString("D")))
            throw new OperationConflictException();
        return next;
    }

    internal ConfigurationBatchResult? LookupProjectedSave(OperationIdentity operation, Guid sessionId)
    {
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        if (OperationRows.ReadExisting(connection, transaction, operation) is null) return null;
        RequireTerminal(Required(connection, transaction, sessionId, operation.SubjectId), operation.OperationId, ConfigurationEditPhase.Saved);
        return _batches.ReadResult(connection, transaction, operation.OperationId);
    }

    internal ConfigurationBatchResult PublishProjected(OperationIdentity operation, ConfigurationEditCompletion captured,
        ConfigurationRevisionBatch publication, DateTimeOffset acceptedAt)
    {
        var session = Read(captured.SessionId, operation.SubjectId) ?? throw new ConfigurationException("configuration_edit_missing");
        ConfigurationEditPolicy.RequireCompletion(session, captured);
        var bindingId = session.Resources[0].Address.BindingId;
        if (publication.Changes.Any(change => change.Address.BindingId != bindingId ||
            change.ExpectedBindingRevision != session.ExpectedBindingRevision ||
            change.Address.ResourceId.StartsWith("$editor:", StringComparison.Ordinal)) ||
            publication.Changes.Count(change => change.Address.ResourceId == BindingConfigurationSource.ResourceId) != 1)
            throw new ConfigurationException("configuration_edit_resources_changed");
        using var prepared = _batches.Prepare(publication);
        return prepared.Use((batch, manifests) => _database.Write((connection, transaction) =>
        {
            if (!OperationRows.Accept(connection, transaction, operation, acceptedAt).IsNew)
            {
                RequireTerminal(Required(connection, transaction, session.SessionId, operation.SubjectId), operation.OperationId, ConfigurationEditPhase.Saved);
                return _batches.ReadResult(connection, transaction, operation.OperationId, batch);
            }
            session = Required(connection, transaction, session.SessionId, operation.SubjectId);
            ConfigurationEditPolicy.RequireCompletion(session, captured);
            RequireBaseline(connection, transaction, session);
            RequireJournalPhase(connection, transaction, session, JournalPhase.Committed);
            var saved = _batches.PublishInside(connection, transaction, operation.OperationId, batch, manifests, null);
            ConfigurationEditRows.Advance(connection, transaction, session, ConfigurationEditPhase.Saved, operation.OperationId);
            CompleteOperation(connection, transaction, operation.OperationId);
            return saved;
        }, durable: true));
    }

    public ConfigurationEditStatus? LookupCancel(OperationIdentity operation, ConfigurationEditCancel cancel)
    {
        Require(operation, CancelIdentity(operation.OperationId, operation.SubjectId, cancel));
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        if (OperationRows.ReadExisting(connection, transaction, operation) is null) return null;
        var session = Required(connection, transaction, cancel.SessionId, operation.SubjectId);
        RequireTerminal(session, operation.OperationId, ConfigurationEditPhase.Cancelled);
        return session;
    }

    public ConfigurationEditStatus Cancel(OperationIdentity operation, ConfigurationEditCancel cancel, DateTimeOffset acceptedAt)
    {
        var replay = LookupCancel(operation, cancel);
        if (replay is not null) return replay;
        var session = Read(cancel.SessionId, operation.SubjectId) ?? throw new ConfigurationException("configuration_edit_missing");
        RequireOpen(session, cancel.ExpectedSessionRevision, default);
        return _database.Write((connection, transaction) =>
        {
            if (!OperationRows.Accept(connection, transaction, operation, acceptedAt).IsNew)
            {
                var original = Required(connection, transaction, session.SessionId, operation.SubjectId);
                RequireTerminal(original, operation.OperationId, ConfigurationEditPhase.Cancelled);
                return original;
            }
            session = Required(connection, transaction, session.SessionId, operation.SubjectId);
            RequireOpen(session, cancel.ExpectedSessionRevision, default);
            RequireJournalPhase(connection, transaction, session, JournalPhase.Committed);
            ConfigurationEditRows.Advance(connection, transaction, session, ConfigurationEditPhase.Cancelled, operation.OperationId);
            CompleteOperation(connection, transaction, operation.OperationId); CompleteOperation(connection, transaction, session.SessionId);
            return Required(connection, transaction, session.SessionId, operation.SubjectId) with { IsNew = true };
        }, false);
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
            var saved = ConfigurationRevisionRows.Current(connection, transaction, resource.Address, _snapshots, null)?.Revision;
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
        ConfigurationEditRows.Read(connection, transaction, sessionId, subject) ?? throw new IOException("configuration_edit_missing");
    private static string Digest<T>(T value) => Convert.ToHexStringLower(SHA256.HashData(BoundedJson.Serialize(value, null)));
    private static void Require(OperationIdentity operation, OperationIdentity expected)
    { if (operation != expected) throw new OperationConflictException(); }
    private static void CompleteOperation(SqliteConnection connection, SqliteTransaction transaction, Guid operationId)
    {
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "UPDATE main.operations SET status='completed' WHERE operation_id=$operation;";
        command.Parameters.AddWithValue("$operation", operationId.ToString("D")); command.ExecuteNonQuery();
    }
}

internal static class ConfigurationEditRows
{
    internal static ConfigurationEditStatus? Read(SqliteConnection connection, SqliteTransaction? transaction, Guid sessionId, string subject)
    {
        using var command = Command(connection, transaction, sessionId);
        command.CommandText = """
            SELECT s.revision,s.phase,s.expected_binding_revision,s.completion_operation_id,s.resources_json,o.subject_id,o.operation_kind
            FROM main.configuration_edit_sessions s JOIN main.operations o ON o.operation_id=s.session_id
            WHERE s.session_id=$session;
            """;
        using var row = command.ExecuteReader();
        if (!row.Read()) return null;
        if (row.GetString(5) != subject) throw new OperationConflictException();
        var resources = JsonSerializer.Deserialize<ImmutableArray<ConfigurationEditResource>>(row.GetString(4), RuntimeDocumentFile.Json);
        if (resources.IsDefaultOrEmpty || resources.Length > 32) throw new IOException("configuration_edit_metadata_unrecognized");
        return new(sessionId, row.GetInt64(0), (ConfigurationEditPhase)row.GetInt32(1), row.GetInt64(2), resources,
            row.IsDBNull(3) ? null : row.GetGuid(3), false) { IsDraft = row.GetString(6) == ConfigurationEditStore.DraftBeginKind };
    }

    internal static void Insert(SqliteConnection connection, SqliteTransaction transaction, Guid sessionId,
        ConfigurationEditRequest request, ImmutableArray<ConfigurationEditResource> resources) =>
        DatabaseConnections.Execute(connection, transaction, """
            INSERT INTO main.configuration_edit_sessions(session_id,revision,phase,binding_id,expected_binding_revision,source_request_digest,resources_json)
            VALUES($0,1,0,$1,$2,$3,$4);
            """, sessionId, request.Targets[0].Address.BindingId, request.ExpectedBindingRevision, request.SourceRequestDigest,
            JsonSerializer.Serialize(resources, RuntimeDocumentFile.Json));

    internal static void Advance(SqliteConnection connection, SqliteTransaction transaction, ConfigurationEditStatus session,
        ConfigurationEditPhase next, Guid? completion)
    {
        using var command = Command(connection, transaction, session.SessionId);
        command.CommandText = "UPDATE main.configuration_edit_sessions SET revision=revision+1,phase=$next,completion_operation_id=$completion " +
            "WHERE session_id=$session AND revision=$expected AND phase=$before;";
        command.Parameters.AddWithValue("$next", (int)next); command.Parameters.AddWithValue("$before", (int)session.Phase);
        command.Parameters.AddWithValue("$expected", session.Revision); command.Parameters.AddWithValue("$completion", (object?)completion?.ToString("D") ?? DBNull.Value);
        if (command.ExecuteNonQuery() != 1) throw new ConfigurationException("configuration_edit_revision_conflict");
    }

    internal static SqliteCommand Command(SqliteConnection connection, SqliteTransaction? transaction, Guid sessionId)
    {
        var command = connection.CreateCommand(); command.Transaction = transaction;
        command.Parameters.AddWithValue("$session", sessionId.ToString("D")); return command;
    }
}
