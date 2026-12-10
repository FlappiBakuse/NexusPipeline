using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using System.Globalization;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Extensions;

public sealed class ExtensionQueryService : IExtensionOperationQueries
{
    private readonly InstanceLease _lease;
    private readonly NexusStateDatabase _database;
    private readonly OperationQueryService _operations;

    public ExtensionQueryService(RuntimeInstance instance, InstanceLease lease, NexusStateDatabase database,
        ContractReader contracts, PayloadApplyRoots roots)
    {
        _operations = new(instance, lease, database);
        _lease = lease; _database = database;
    }

    public ExtensionApplyState? Read(Guid operationId, string subject) => _lease.PublishExecution(() => _lease.IsSimulation
        ? _lease.DebugExtensions?.ReadOperation(operationId, subject) : ReadCore(operationId, subject));

    public ExtensionOperationPage List(string subject, int offset, int limit) => _lease.PublishExecution<ExtensionOperationPage>(() =>
    {
        if (subject is not { Length: >= 1 and <= 256 } || subject.Any(char.IsControl) ||
            offset is < 0 or > 10000 || limit is < 1 or > 50) throw new ArgumentException("extension_operation_page_invalid");
        if (_lease.IsSimulation) return _lease.DebugExtensions?.ListOperations(subject, offset, limit) ?? new([], null);
        using var connection = DatabaseConnections.Open(_database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT operation_id,created_at FROM main.operations WHERE subject_id=$subject AND operation_kind='extension.apply' " +
            "ORDER BY created_at DESC,operation_id DESC LIMIT $limit OFFSET $offset;";
        command.Parameters.AddWithValue("$subject", subject);
        command.Parameters.AddWithValue("$limit", limit + 1);
        command.Parameters.AddWithValue("$offset", offset);
        var rows = new List<(Guid Id, DateTimeOffset Created)>();
        using (var reader = command.ExecuteReader())
            while (reader.Read()) rows.Add((Guid.ParseExact(reader.GetString(0), "D"),
                DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind)));
        transaction.Commit();
        var items = rows.Take(limit).Select(row =>
        {
            var state = ReadCore(row.Id, subject) ?? throw Invalid();
            return new ExtensionOperationItem(row.Id, row.Created, state.ExtensionId, state.Action,
                state.Operation.Status, state.Outcome);
        }).ToArray();
        return new(items, rows.Count > limit && offset + limit <= 10000 ? offset + limit : null);
    });

    private ExtensionApplyState? ReadCore(Guid operationId, string subject)
    {
        var operation = _operations.Read(operationId, subject);
        if (operation is null || operation.Kind != "extension.apply") return null;
        var receipt = ExtensionInstallService.ReadReceipt(_database, operationId);
        return new(operation, receipt.Request.ExtensionId,
            receipt.Outcome == ExtensionApplyOutcome.Pending ? JournalPhase.Prepared : JournalPhase.Committed,
            receipt.Outcome, receipt.Revision, receipt.Outcome switch
            {
                ExtensionApplyOutcome.Installed => true,
                ExtensionApplyOutcome.Removed => false,
                _ => null
            }, receipt.ActivationId) { Action = Action(receipt.Request.Action) };
    }

    private static IOException Invalid() => new("extension_operation_query_unbound");
    private static ExtensionApplyAction Action(PayloadAction source) => source switch
    {
        PayloadAction.Install => ExtensionApplyAction.Install,
        PayloadAction.Upgrade => ExtensionApplyAction.Upgrade,
        PayloadAction.Remove => ExtensionApplyAction.Remove,
        _ => throw Invalid()
    };
}
