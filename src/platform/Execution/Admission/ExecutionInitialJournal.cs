using NexusPipeline.Core.Configuration;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Maintenance;
using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal static class ExecutionInitialJournal
{
    internal static ExecutionJournal Create(Guid instanceId, RegisteredJournal journal, string runId, string attemptId) => new()
    {
        Format = "nexus.execution.journal", Version = 1, InstanceId = instanceId.ToString("D"),
        JournalId = journal.JournalId.ToString("D"), OperationId = journal.OperationId.ToString("D"), OperationKind = "runAttempt",
        RunId = runId, AttemptId = attemptId, Phase = "prepared", Revision = 1,
        PlanPath = journal.PlanPath, PlanDigest = journal.PlanDigest, UpdatedAt = DateTimeOffset.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'"),
        ResourceKeys = journal.ResourceKeys, Participants = [], Receipts = []
    };
}

public sealed record AttemptAcceptanceResult(OperationAcceptance Acceptance, Guid JournalId, BlobReference Plan) : IExecutionAdmissionReceipt;

public sealed class RunAttemptAcceptance(RuntimeInstance instance, ContractReader contracts, NexusStateDatabase database, IAttemptPersistenceObserver? observer)
{
    public AttemptAcceptanceResult Accept(OperationIdentity operation, RunAttemptPlan candidate, DateTimeOffset acceptedAt)
    {
        RejectDirectStart(operation);
        if (database.InstanceId != instance.InstanceId || operation.OperationId.ToString("D") != candidate.OperationId)
            throw new IOException("attempt_acceptance_identity_unbound");
        var replay = Lookup(operation, candidate);
        if (replay is not null) return replay;
        var codec = new AttemptPlanCodec(instance, contracts, new(instance, contracts));
        using var prepared = codec.Freeze(candidate);
        return AcceptPrepared(operation, prepared, acceptedAt, null, null, null);
    }

    internal AttemptAcceptanceResult AcceptStart(OperationIdentity operation, ExecutionPlanDraft draft,
        PreparedAttemptPlan prepared, DateTimeOffset acceptedAt, PreparedExecutionOrigin? scheduledOrigin, PreparedExecutionRetry? retry)
    {
        var request = draft.Explanation.Selection.Request;
        if (operation != ExecutionStartIdentity.Create(operation.OperationId, operation.SubjectId, request))
            throw new OperationConflictException();
        var replay = LookupStart(operation);
        if (replay is not null) return replay;
        var intended = draft.ReadPlan() ?? throw new IOException("execution_start_plan_unbound");
        var candidate = prepared.Plan.ReadWire();
        if (candidate.ExecutionPlan.Sha256 != draft.PlanDigest || candidate.ExecutionPlan.RelativePath != $"blobs/plans/{draft.PlanDigest}.json" ||
            candidate.ExecutionPlan.SizeBytes != intended.Export().LongLength)
            throw new IOException("execution_start_plan_unbound");
        return AcceptPrepared(operation, prepared, acceptedAt, request, scheduledOrigin, retry);
    }

    private AttemptAcceptanceResult AcceptPrepared(OperationIdentity operation, PreparedAttemptPlan prepared,
        DateTimeOffset acceptedAt, ExecutionSelectionRequest? request, PreparedExecutionOrigin? scheduledOrigin, PreparedExecutionRetry? retry)
    {
        ExecutionRetryIntent? retryIntent = null;
        if (retry is not null)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            retryIntent = retry.Intent;
        }
        var plan = prepared.Plan.ReadWire();
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot ||
            operation.OperationId.ToString("D") != plan.OperationId) throw new IOException("attempt_acceptance_identity_unbound");
        var journal = new RegisteredJournal(Guid.Parse(plan.JournalId), operation.OperationId, JournalKind.RunAttempt, JournalPhase.Prepared, 1,
            prepared.Reference.RelativePath, prepared.Reference.Sha256, Array.AsReadOnly(plan.ResourceKeys.ToArray()));
        var total = new ExecutionPlanCodec(instance, contracts, new(instance, contracts)).Read(AttemptPlanCodec.Reference(plan.ExecutionPlan));
        var wire = total.ReadWire();
        if (request is not null && wire.SettingsRevision != request.ExpectedSettingsRevision)
            throw new ExecutionSelectionException("execution_settings_revision_conflict");
        var configurations = request is null ? null : ExecutionConfigurationCursors.Read(instance, contracts, plan, wire);
        if (retry is not null)
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            retry.RequireConfigurations(configurations ?? throw new IOException("configuration_retry_source_unbound"));
        }
        var claims = ExecutionPlanResources.Claims(wire);
        var writer = JournalWriterRegistration.CurrentWriter;
        var result = database.Write((connection, transaction) =>
        {
            if (request is not null && OperationRows.ReadExisting(connection, transaction, operation) is null)
            {
                ExecutionRetryRows.RequireExplicit(connection, transaction, operation.OperationId, retryIntent);
                PreparedExecutionOrigin.RequireExplicitOrigin(connection, transaction, operation.OperationId, scheduledOrigin);
                if (retry is not null)
                {
                    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                    retry.RequireInside(connection, transaction, operation, request, plan, wire);
                }
                else
                {
                    scheduledOrigin?.RequireCurrentInside(connection, transaction, operation, request, plan, wire);
                    RequireSourceCursors(connection, transaction, request);
                    configurations!.RequireCurrent(database, connection, transaction);
                    JudgementNetworkBinding.RequireCurrent(connection, transaction, wire);
                    ExecutionRetryAuthority.RequireFrozenSettings(connection, transaction, wire);
                }
            }
            var receipt = OperationRecoveryStore.AcceptPreparedInside(connection, transaction, operation, journal, [], acceptedAt, claims, writer);
            if (request is not null && receipt.Acceptance.IsNew)
                StartSourceRows.Insert(connection, transaction, operation, request, plan, retryIntent?.PreviousOperationId);
            return receipt;
        }, false);
        if (!result.Acceptance.IsNew)
        {
            var original = new OperationRecoveryStore(database).ReadJournal(result.JournalId);
            if (request is null && original.PlanDigest != prepared.Reference.Sha256) throw new OperationConflictException();
            var reference = AttemptPreparedBinding.Reference(instance, original);
            JournalClaimInventory.VerifyAttempt(instance, database, contracts, original, null);
            return new(result.Acceptance, original.JournalId, reference);
        }
        observer?.Reached(AttemptPersistencePoint.AcceptanceCommitted, journal.JournalId, 1, JournalPhase.Prepared);
        MaterializeInitial(journal, plan);
        return new(result.Acceptance, journal.JournalId, prepared.Reference);
    }

    internal AttemptAcceptanceResult? LookupStart(OperationIdentity operation)
    {
        if (database.InstanceId != instance.InstanceId || database.RuntimeRoot != instance.RuntimeRoot || operation.Kind != "execution.start")
            throw new IOException("attempt_acceptance_identity_unbound");
        OperationAcceptance accepted;
        RegisteredJournal journal;
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
        using (var transaction = DatabaseConnections.BeginRead(connection))
        {
            var existing = OperationRows.ReadExisting(connection, transaction, operation);
            if (existing is null) return null;
            accepted = existing;
            using var command = connection.CreateCommand(); command.Transaction = transaction;
            command.CommandText = "SELECT initial_journal_id FROM main.operations WHERE operation_id=$operation;";
            command.Parameters.AddWithValue("$operation", operation.OperationId.ToString("D"));
            var id = command.ExecuteScalar() as string ?? throw new IOException("accepted_operation_requires_reconciliation");
            journal = OperationRecoveryStore.ReadInside(connection, transaction, Guid.Parse(id));
            if (journal.OperationId != operation.OperationId || journal.Kind != JournalKind.RunAttempt)
                throw new IOException("attempt_acceptance_identity_unbound");
            var source = StartSourceRows.Read(connection, transaction, operation.OperationId);
            if (source.JournalId != journal.JournalId || source.Identity != operation) throw new OperationConflictException();
            StartSourceRows.RequireAttempt(source, new AttemptPlanCodec(instance, contracts, new(instance, contracts))
                .Read(AttemptPreparedBinding.Reference(instance, journal)).ReadWire());
            transaction.Commit();
        }
        JournalClaimInventory.VerifyAttempt(instance, database, contracts, journal, null);
        return new(accepted, journal.JournalId, AttemptPreparedBinding.Reference(instance, journal));
    }

    private void RequireSourceCursors(SqliteConnection connection, SqliteTransaction transaction, ExecutionSelectionRequest request)
    {
        if (database.AutomationConfig.ReadRevision(connection, transaction) != request.ExpectedCatalogRevision)
            throw new ExecutionSelectionException("execution_catalog_revision_conflict");
        var settings = HostSettingsRows.ReadCurrent(connection, transaction);
        if (settings.Revision != request.ExpectedSettingsRevision)
            throw new ExecutionSelectionException("execution_settings_revision_conflict");
        HostSettingsRows.EnsureFrozen(connection, transaction, settings);
    }

    public AttemptAcceptanceResult? Lookup(OperationIdentity operation, RunAttemptPlan candidate)
    {
        RejectDirectStart(operation);
        if (database.InstanceId != instance.InstanceId || operation.OperationId.ToString("D") != candidate.OperationId)
            throw new IOException("attempt_acceptance_identity_unbound");
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        var accepted = OperationRows.ReadExisting(connection, transaction, operation);
        if (accepted is null) return null;
        var journal = new OperationRecoveryStore(database).ReadOperationJournal(operation.OperationId);
        if (Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(candidate))) != journal.PlanDigest)
            throw new OperationConflictException();
        JournalClaimInventory.VerifyAttempt(instance, database, contracts, journal, null);
        return new(accepted, journal.JournalId, AttemptPreparedBinding.Reference(instance, journal));
    }

    private static void RejectDirectStart(OperationIdentity operation)
    {
        if (operation.Kind == "execution.start") throw new IOException("execution_start_requires_opaque_draft");
    }

    internal void MaterializeInitial(RegisteredJournal journal, RunAttemptPlan plan)
    {
        var document = ExecutionInitialJournal.Create(instance.InstanceId, journal, plan.RunId, plan.AttemptId);
        new OperationStateStore(instance, contracts).Create(JsonSerializer.SerializeToUtf8Bytes(document));
        observer?.Reached(AttemptPersistencePoint.JournalCreated, journal.JournalId, 1, JournalPhase.Prepared);
    }
}
