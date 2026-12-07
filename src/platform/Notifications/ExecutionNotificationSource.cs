using System.Collections.Immutable;
using System.Text.Json;
using System.Runtime.Versioning;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Notifications;

internal sealed class ExecutionNotificationSource
{
    internal AttemptReceipt Receipt { get; }
    internal ImmutableArray<NotificationRoute> Routes { get; }
    internal ImmutableArray<ExecutionStepFact> Facts { get; }
    internal ImmutableArray<NotificationBindingLabel> Bindings { get; }

    private ExecutionNotificationSource(AttemptReceipt receipt, ImmutableArray<NotificationRoute> routes,
        ImmutableArray<ExecutionStepFact> facts, ImmutableArray<NotificationBindingLabel> bindings)
    {
        Receipt = receipt;
        Routes = routes;
        Facts = facts;
        Bindings = bindings;
    }

    [SupportedOSPlatform("windows")]
    internal static ExecutionNotificationSource? ReadActual(RuntimeInstance instance, NexusStateDatabase database,
        ContractReader contracts, ExecutionRunFinality finality, AttemptReceipt receipt)
    {
        if (instance.InstanceId != database.InstanceId || instance.RuntimeRoot != database.RuntimeRoot)
            throw Invalid();
        finality.RequireDatabase(database);
        var decision = finality.ReadDecision(receipt);
        if (!decision.IsFinal && !ExecutionRecordProjection.RequireRecoveredRecord(instance, database, contracts, receipt)) return null;
        var bound = AttemptPreparedBinding.Read(instance, contracts, database, receipt.JournalId, null);
        var document = bound.ValidatedRead.History[^1];
        if (!bound.IsExecutionStart || bound.Plan.OperationId != receipt.OperationId.ToString("D") ||
            bound.Plan.AttemptId != receipt.Facts.AttemptId.ToString("D") ||
            bound.Plan.RunId != receipt.Facts.RunId.ToString("D") ||
            AttemptPreparedBinding.ExpectedReceipt(bound.Plan,
                document) != receipt)
            throw Invalid();
        var total = bound.Total;
        if (ProjectInitializationPlan.IsInitialization(total)) return null;
        var definition = new BlobReference(total.DefinitionBundle.RelativePath, total.DefinitionBundle.SizeBytes, total.DefinitionBundle.Sha256);
        var bundle = ReadBundle(instance, contracts, definition);
        var routes = ReadRoutes(total, bundle);
        var facts = OrderedFacts(bound.Plan, total, document.Root, receipt);
        var bindings = bundle.Bindings.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var scripts = bundle.Scripts.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var users = bundle.Users.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var labels = total.Selection.Select(item =>
        {
            var binding = bindings[item.BindingId];
            return new NotificationBindingLabel(Guid.Parse(binding.Id), scripts[binding.ScriptId].Name, users[binding.UserId].Name,
                item.Disposition, item.ReasonCode, total.Steps.Where(step => step.BindingId == binding.Id).Select(step => step.StepId).ToImmutableArray());
        }).ToImmutableArray();
        return new(receipt, routes, facts, labels);
    }

    internal static ImmutableArray<ExecutionStepFact> OrderedFacts(RunAttemptPlan attempt, ExecutionPlan total,
        JsonElement journal, AttemptReceipt receipt)
    {
        var terminal = AttemptResultCodec.Read(journal, attempt);
        if (terminal?.Mode == "executed") return StepResultCodec.CompletedFacts(journal, total, attempt.ExecutionPlan.Sha256);
        if (receipt.Facts.Engine != EngineOutcome.NotStarted ||
            terminal is null && !NoEffectReceipt.Recorded(journal)) throw Invalid();
        return total.Steps.Select(step => new ExecutionStepFact(step.StepId, EngineOutcome.NotStarted,
            BusinessOutcome.Unverified, receipt.Facts.ReasonCode)).ToImmutableArray();
    }

    internal static void RequirePublishedRecord(Microsoft.Data.Sqlite.SqliteConnection connection,
        Microsoft.Data.Sqlite.SqliteTransaction transaction, AttemptReceipt receipt)
    {
        if (AttemptReceiptStore.ReadInside(connection, transaction, receipt.Facts.AttemptId) != receipt) throw Invalid();
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT attempt_id,attempt_ordinal,engine_outcome,business_outcome,lifecycle_outcome,recovery_outcome,reason_code " +
            "FROM main.run_records WHERE run_id=$run;";
        command.Parameters.AddWithValue("$run", receipt.Facts.RunId.ToString("D"));
        using var row = command.ExecuteReader(); var facts = receipt.Facts;
        if (!row.Read() || row.GetString(0) != facts.AttemptId.ToString("D") || row.GetInt32(1) != facts.Ordinal ||
            row.GetInt32(2) != (int)facts.Engine || row.GetInt32(3) != (int)facts.Business ||
            row.GetInt32(4) != (int)facts.Lifecycle || row.GetInt32(5) != (int)facts.Recovery || row.GetString(6) != facts.ReasonCode)
            throw Invalid();
    }

    internal static AutomationBundle ReadBundle(RuntimeInstance instance, ContractReader contracts, BlobReference reference)
    {
        if (reference.SizeBytes is < 1 or > StrictJson.MaximumBytes) throw Invalid();
        using var input = new RuntimePayloadStore(instance, contracts).OpenVerified(reference);
        var bytes = new byte[checked((int)input.Length)]; input.ReadExactly(bytes);
        return ExecutionPlanCodec.ReadDefinitions(bytes);
    }

    internal static ImmutableArray<NotificationRoute> ReadRoutes(ExecutionPlan total, AutomationBundle bundle)
    {
        var users = bundle.Users.ToDictionary(item => item.Id, StringComparer.Ordinal);
        var bindings = bundle.Bindings.Select(item => NexusPipeline.Platform.Automation.AutomationPolicyCodec.Resolve(users[item.UserId], item))
            .ToDictionary(item => item.Id, StringComparer.Ordinal);
        var selected = total.Selection.DistinctBy(item => item.BindingId, StringComparer.Ordinal).Select(item =>
        {
            if (!bindings.TryGetValue(item.BindingId, out var binding)) throw Invalid();
            return new BindingRouteInput(Guid.ParseExact(binding.Id, "D"), binding.NotifyEnabled,
                binding.NotificationTaskIds.Select(id => Guid.ParseExact(id, "D")).ToImmutableArray());
        }).ToImmutableArray();
        QueueRouteInput? queue = null;
        if (total.QueueId is { } queueId)
        {
            var saved = bundle.Queues.SingleOrDefault(item => item.Id == queueId) ?? throw Invalid();
            queue = new(Guid.ParseExact(saved.Id, "D"), saved.NotifyEnabled,
                saved.NotificationTaskIds.Select(id => Guid.ParseExact(id, "D")).ToImmutableArray(),
                selected.Select(item => item.BindingId).ToImmutableArray());
        }
        return NotificationRoutingPolicy.SelectFrozen(queue, selected);
    }

    internal static IOException Invalid() => new("notification_execution_source_unbound");
}
