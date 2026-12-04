using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Storage.Journals;

public sealed class OperationStateStore(RuntimeInstance instance, ContractReader contracts)
{
    private readonly string _databasePath = DatabaseLayout.RuntimePath(instance);
    internal RuntimeInstance Instance => instance;
    internal ContractReader Contracts => contracts;

    public bool Exists(Guid id) => ReadInside((connection, transaction) => OperationStateRows.Exists(connection, transaction, id));

    public JournalDocument Create(ReadOnlyMemory<byte> bytes)
    {
        var document = Parse(bytes);
        if (document.Revision != 1 || document.Phase != JournalPhase.Prepared ||
            document.Root.GetProperty("receipts").GetArrayLength() != 0) throw new IOException("journal_initial_state_invalid");
        VerifyPlan(document.PlanPath, document.PlanDigest);
        return WriteInside((connection, transaction) =>
        {
            OperationStateRows.Insert(connection, transaction, document);
            return document;
        });
    }

    public JournalDocument Read(Guid id) => Read(id, (ConfigurationPlanCodec.OpenedPlan?)null);

    internal JournalDocument Read(Guid id, ConfigurationPlanCodec.OpenedPlan? plan)
    {
        var current = ReadInside((connection, transaction) => OperationStateRows.Read(connection, transaction, instance.InstanceId, id)) ?? throw Missing();
        plan?.RequireReference(instance, current);
        return current;
    }

    internal JournalDocument? ReadAt(Guid id, long revision) =>
        ReadInside((connection, transaction) => OperationStateRows.Read(connection, transaction, instance.InstanceId, id, revision));

    public IReadOnlyList<JournalDocument> ReadAllRevisions(Guid id) =>
        ReadInside((connection, transaction) => OperationStateRows.ReadTransitions(connection, transaction, instance.InstanceId, id));

    internal IReadOnlyList<JournalDocument> ReadAfter(Guid id, long revision) =>
        ReadInside((connection, transaction) => OperationStateRows.ReadTransitions(connection, transaction, instance.InstanceId, id, revision));

    public JournalDocument Append(Guid journalId, long expectedRevision, ReadOnlyMemory<byte> bytes,
        NoEffectEvidence? noEffect = null, bool hasVerifiedRecoveryEvidence = false)
    {
        var next = Parse(bytes);
        var receipts = next.Root.GetProperty("receipts");
        var durable = receipts.GetArrayLength() > 0 && receipts[receipts.GetArrayLength() - 1].GetProperty("effect").GetString() == "started";
        return WriteInside((connection, transaction) =>
        {
            var current = OperationStateRows.Read(connection, transaction, instance.InstanceId, journalId) ?? throw Missing();
            if (current.Revision != expectedRevision) throw new IOException("journal_revision_conflict");
            if (current.Revision >= JournalCapacityLimits.MaximumRevisions) throw Missing();
            JournalDocument.ValidateSuccessor(current, next);
            if (current.Phase != next.Phase &&
                !JournalTransitionPolicy.CanMove(current.Kind, current.Phase, next.Phase, noEffect, hasVerifiedRecoveryEvidence))
                throw new IOException("journal_transition_rejected");
            OperationStateRows.Insert(connection, transaction, next);
            return next;
        }, durable);
    }

    internal void VerifyReferencedPlan(RegisteredJournal registered) => VerifyPlan(registered.PlanPath, registered.PlanDigest);

    private JournalDocument Parse(ReadOnlyMemory<byte> bytes)
    {
        var document = JournalDocument.Read(bytes, contracts);
        if (document.InstanceId != instance.InstanceId) throw new IOException("journal_instance_mismatch");
        return document;
    }

    private void VerifyPlan(string path, string digest)
    {
        var reference = RuntimePayloadStore.PlanReference(instance, path, digest);
        new RuntimePayloadStore(instance, contracts).Verify(reference);
    }

    private T ReadInside<T>(Func<SqliteConnection, SqliteTransaction, T> read)
    {
        var path = HistoryReadScope.ReadPath(instance);
        if (DatabaseTransactionContext.Find(path) is { } ambient) return read(ambient.Connection, ambient.Transaction);
        using var connection = DatabaseConnections.Open(path, readOnly: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        DatabaseInspector.VerifyIdentity(connection, instance.InstanceId, transaction);
        return read(connection, transaction);
    }

    private T WriteInside<T>(Func<SqliteConnection, SqliteTransaction, T> write, bool durable = false)
    {
        if (DatabaseTransactionContext.Find(_databasePath) is { } ambient)
        {
            if (durable && !ambient.Durable) throw new IOException("operation_state_durable_transaction_required");
            return write(ambient.Connection, ambient.Transaction);
        }
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: false);
        if (durable) DatabaseConnections.SetDurability(connection, true);
        try
        {
            using var transaction = connection.BeginTransaction(deferred: false);
            var result = write(connection, transaction);
            transaction.Commit();
            return result;
        }
        finally
        {
            if (durable) DatabaseConnections.SetDurability(connection, false);
        }
    }

    private static IOException Missing() => new("journal_history_limit_or_missing");
}
