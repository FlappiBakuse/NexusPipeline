using NexusPipeline.Platform.Maintenance;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Operations;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Security;

internal sealed record SecretRetirementDescription(string State, Guid? JournalId, BlobReference? Plan);

internal sealed class SecretFieldRetirement : IDisposable
{
    private readonly RuntimeInstance _instance;
    private readonly Guid _secretId;
    private readonly Guid _operationId;
    private readonly FrozenFileCleanup? _plan;
    private readonly BlobReference? _reference;
    private readonly IDisposable? _held;
    private readonly JournalWriter _writer;

    private SecretFieldRetirement(RuntimeInstance instance, Guid id, Guid operationId, FrozenFileCleanup? plan,
        BlobReference? reference, IDisposable? held)
    {
        _instance = instance; _secretId = id; _operationId = operationId;
        _plan = plan; _reference = reference; _held = held; _writer = JournalWriterRegistration.CurrentWriter;
    }

    internal static SecretFieldRetirement Prepare(RuntimeInstance instance, NexusStateDatabase database, Guid operationId, Guid id)
    {
        BlobReference candidate;
        using (var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true))
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "SELECT digest,size_bytes,state FROM main.secret_payloads WHERE secret_id=$id;";
            command.Parameters.AddWithValue("$id", id.ToString("D"));
            using var row = command.ExecuteReader();
            if (!row.Read() || row.GetString(2) != "committed") throw new IOException("secret_retirement_owner_unverified");
            candidate = new($"secrets/payloads/{id:D}-{row.GetString(0)}.dpapi", row.GetInt64(1), row.GetString(0));
        }
        CleanupCandidateFiles.Validate(candidate);
        var blobs = new RuntimePayloadStore(instance, new());
        FrozenFileCleanup plan;
        try { plan = new CleanupPlanCodec(instance, new(), blobs, null, null).Capture(operationId, Guid.NewGuid(), [candidate]); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Unknown bytes retain an explicit retirement fact, without receiving a deletion plan.
            return new(instance, id, operationId, null, null, null);
        }
        var reference = new CleanupPlanCodec(instance, new(), blobs, null, null).Persist(plan);
        return new(instance, id, operationId, plan, reference, blobs.OpenVerified(reference));
    }

    internal void RegisterInside(SqliteConnection connection, SqliteTransaction transaction)
    {
        if (_plan is not null && _reference is not null)
        {
            var journal = new RegisteredJournal(_plan.JournalId, _operationId, JournalKind.FileCleanup, JournalPhase.Prepared, 1,
                _reference.RelativePath, _reference.Sha256, _plan.Items.Select(value => CleanupCandidateFiles.ResourceKey(value.Blob)).ToArray());
            var effects = _plan.Items.Select(value => new FileEffect(journal.JournalId, value.StepId, FileEffectAction.RemoveOwned,
                FileEffectState.Pending, _reference.Sha256, null)).ToArray();
            OperationRecoveryStore.RegisterInside(connection, transaction, journal, effects, _writer, default);
        }
        using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "UPDATE main.secret_payloads SET state='retired' WHERE secret_id=$id AND state='committed' " +
                "AND NOT EXISTS(SELECT 1 FROM main.secret_fields WHERE secret_id=$id);";
            command.Parameters.AddWithValue("$id", _secretId.ToString("D"));
            if (command.ExecuteNonQuery() != 1) throw new IOException("secret_retirement_reference_changed");
            command.CommandText = "INSERT INTO main.secret_retirements VALUES($id,$operation,$journal,$state);";
            command.Parameters.AddWithValue("$operation", _operationId.ToString("D"));
            command.Parameters.AddWithValue("$journal", _plan is null ? DBNull.Value : _plan.JournalId.ToString("D"));
            command.Parameters.AddWithValue("$state", _plan is null ? "unverified" : "planned");
            command.ExecuteNonQuery();
        }
    }

    internal void Materialize(NexusStateDatabase database)
    {
        if (_plan is null) return;
        var registered = new OperationRecoveryStore(database).ReadJournal(_plan.JournalId);
        new FileCleanupAcceptance(_instance, new(), database, null, null).MaterializeInitial(registered);
    }

    internal SecretRetirementDescription Describe() => new(_plan is null ? "unverified" : "planned", _plan?.JournalId, _reference);

    internal NotificationSecretRetirement DescribeNotification()
    {
        var description = Describe();
        return new(description.State, description.JournalId, description.Plan);
    }

    internal static SecretFieldRetirement FromDescription(RuntimeInstance instance, Guid operationId, Guid before, SecretRetirementDescription description)
    {
        if (description.State == "unverified") return new(instance, before, operationId, null, null, null);
        if (description.State != "planned") throw new IOException("secret_retirement_frozen_scope_unbound");
        var reference = description.Plan ?? throw new IOException("secret_retirement_plan_missing");
        var blobs = new RuntimePayloadStore(instance, new());
        var frozen = new CleanupPlanCodec(instance, new(), blobs, null, null).Read(reference);
        if (frozen.OperationId != operationId || frozen.JournalId != description.JournalId ||
            frozen.Items.Count != 1 || CleanupCandidateFiles.SecretId(frozen.Items[0].Blob) != before)
            throw new IOException("secret_retirement_frozen_scope_unbound");
        return new(instance, before, operationId, frozen, reference, blobs.OpenVerified(reference));
    }

    public void Dispose() => _held?.Dispose();
}
