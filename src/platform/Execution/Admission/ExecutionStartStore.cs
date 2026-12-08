using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ExecutionTarget = NexusPipeline.Core.Execution.ExecutionTarget;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Operations;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Execution;

internal sealed record ExecutionStart(OperationIdentity Identity, Guid RunId, Guid JournalId,
    ExecutionSelectionRequest Request, Guid? RetrySourceOperationId, int AttemptOrdinal);

internal static class ExecutionStartStore
{
    internal static ExecutionStart Read(SqliteConnection connection, SqliteTransaction transaction, Guid operationId)
    {
        using var command = DatabaseConnections.Command(connection, transaction, """
            SELECT subject_id,request_digest,initial_journal_id,execution_run_id,execution_attempt_ordinal,
                execution_request_json,execution_previous_operation_id
            FROM main.operations WHERE operation_id=$0 AND operation_kind='execution.start';
            """, operationId.ToString("D"));
        using var row = command.ExecuteReader();
        if (!row.Read() || row.IsDBNull(2) || row.IsDBNull(3) || row.IsDBNull(4) || row.IsDBNull(5)) throw Invalid();
        var request = ExecutionStartIdentity.Decode(Encoding.UTF8.GetBytes(row.GetString(5)));
        var identity = ExecutionStartIdentity.Create(operationId, row.GetString(0), request);
        var run = Guid.ParseExact(row.GetString(3), "D");
        var journal = Guid.ParseExact(row.GetString(2), "D");
        var ordinal = row.GetInt32(4);
        var prior = row.IsDBNull(6) ? (Guid?)null : Guid.ParseExact(row.GetString(6), "D");
        if (row.GetString(1) != identity.RequestDigest || run == Guid.Empty || journal == Guid.Empty ||
            prior == Guid.Empty || prior == operationId || (prior is null) != (ordinal == 1)) throw Invalid();
        return new(identity, run, journal, request, prior, ordinal);
    }

    internal static void Insert(SqliteConnection connection, SqliteTransaction transaction, OperationIdentity identity,
        ExecutionSelectionRequest request, RunAttemptPlan attempt, Guid? retrySource)
    {
        if (identity != ExecutionStartIdentity.Create(identity.OperationId, identity.SubjectId, request) ||
            attempt.OperationId != identity.OperationId.ToString("D")) throw Invalid();
        using var command = DatabaseConnections.Command(connection, transaction, """
            UPDATE main.operations SET execution_run_id=$0, execution_attempt_ordinal=$1, execution_request_json=$2,
                execution_previous_operation_id=$3 WHERE operation_id=$4 AND initial_journal_id=$5
                AND operation_kind='execution.start' AND execution_run_id IS NULL;
            """, attempt.RunId, attempt.AttemptOrdinal, Encoding.UTF8.GetString(ExecutionStartIdentity.Encode(request)),
            retrySource is { } prior ? prior.ToString("D") : DBNull.Value, attempt.OperationId, attempt.JournalId);
        if (command.ExecuteNonQuery() != 1) throw Invalid();
    }

    internal static void VerifyInventory(RuntimeInstance instance, NexusStateDatabase database, ContractReader contracts)
    {
        using var connection = DatabaseConnections.Open(database.DatabasePath, readOnly: true, allowPooling: true);
        using var transaction = DatabaseConnections.BeginRead(connection);
        using var command = connection.CreateCommand(); command.Transaction = transaction;
        command.CommandText = "SELECT operation_id FROM main.operations WHERE operation_kind='execution.start' ORDER BY operation_id;";
        var operations = new List<Guid>();
        using (var reader = command.ExecuteReader()) while (reader.Read()) operations.Add(Guid.ParseExact(reader.GetString(0), "D"));
        foreach (var id in operations)
        {
            var source = Read(connection, transaction, id);
            var parent = NexusPipeline.Platform.Storage.Sqlite.OperationRecoveryStore.ReadInside(connection, transaction, source.JournalId);
            using var inputs = AttemptPreparedBinding.ReadPlanInputs(instance, contracts, parent);
            var attempt = inputs.Plan;
            RequireAttempt(source, attempt);
            var total = inputs.Total;
            ProjectInitializationPlan.RequireRequest(total, source.Request);
            if (attempt.RunId != source.RunId.ToString("D") || attempt.OperationId != id.ToString("D") ||
                total.SettingsRevision != source.Request.ExpectedSettingsRevision ||
                total.QueueId != (source.Request.Target is QueueTarget queue ? queue.QueueId.ToString("D") : null)) throw Invalid();
            ExecutionConfigurationCursors.Read(instance, contracts, attempt, total).RequireSaved(instance, database, contracts, attempt, total);
            if (source.RetrySourceOperationId is { } prior)
            {
                var original = Read(connection, transaction, prior);
                if (original.RunId != source.RunId || original.Identity.SubjectId != source.Identity.SubjectId ||
                    original.Request != source.Request || original.AttemptOrdinal + 1 != source.AttemptOrdinal) throw Invalid();
            }
        }
    }

    internal static ExecutionStart Original(SqliteConnection connection, SqliteTransaction transaction,
        ExecutionStart source)
    {
        var seen = new HashSet<Guid>();
        var current = source;
        for (var count = 0; count < 99; count++)
        {
            if (!seen.Add(current.Identity.OperationId) || current.RunId != source.RunId ||
                current.Identity.SubjectId != source.Identity.SubjectId || current.Request != source.Request) throw Invalid();
            if (current.RetrySourceOperationId is not { } prior) return current;
            var previous = Read(connection, transaction, prior);
            if (previous.AttemptOrdinal + 1 != current.AttemptOrdinal) throw Invalid();
            current = previous;
        }
        throw Invalid();
    }

    internal static void RequireAttempt(ExecutionStart source, RunAttemptPlan attempt)
    {
        if (attempt.AttemptOrdinal != source.AttemptOrdinal || attempt.RunId != source.RunId.ToString("D") ||
            attempt.OperationId != source.Identity.OperationId.ToString("D") || attempt.JournalId != source.JournalId.ToString("D"))
            throw Invalid();
    }

    private static IOException Invalid() => new("execution_start_source_unbound");
}

internal static class ProjectInitializationPlan
{
    internal static bool IsInitialization(ExecutionPlan plan)
    {
        if (!plan.Steps.Any(step => step.Purpose is not null)) return false;
        if (plan.Steps.Count != 1 || plan.Selection.Count != 1 || plan.QueueId is not null ||
            plan.CompletionAction != "none" || plan.JudgementNetwork is not null || plan.CaptureRuntime is not null)
            throw Invalid();
        var step = plan.Steps[0];
        if (step.Purpose != "initialization" || step.EngineKind != "extensionWorker" || step.Provider is null ||
            step.Provider.Launcher is not null || step.Adapter?.Compiled is null || step.BindingId is null ||
            step.Target is not null || step.JudgementWorker is not null || step.Hooks is { Count: > 0 } ||
            step.LogTargets.Count != 0 || step.UpdateConfigurationAtFinish || step.DependsOn.Count != 0 ||
            step.MaximumAttempts != 1 || step.MaximumSuccessfulRunsPerDay != -1 || step.SelectedTaskIds.Count == 0 ||
            step.Tasks.Any(task => task.WorkflowRole != "technical" || !task.IsEnabled || !task.IsSelected ||
                task.Dependencies.Count != 0 || task.ExecutionTaskId is not null))
            throw Invalid();
        return true;
    }

    internal static void RequireRequest(ExecutionPlan plan, ExecutionSelectionRequest request)
    {
        var initialize = IsInitialization(plan);
        if (initialize != (request.Target is ProjectInitializationTarget) || initialize &&
            plan.Steps[0].BindingId != ((ProjectInitializationTarget)request.Target).BindingId.ToString("D"))
            throw Invalid();
    }

    private static IOException Invalid() => new("execution_initialization_unbound");
}

public static class ExecutionStartIdentity
{
    public static OperationIdentity Create(Guid operationId, string subject, ExecutionSelectionRequest request)
    {
        var bytes = Encode(request);
        return new(operationId, subject, Convert.ToHexStringLower(SHA256.HashData(bytes)), "execution.start");
    }

    internal static byte[] Encode(ExecutionSelectionRequest request)
    {
        request = ExecutionSelectionPolicy.FreezeRequest(request, null);
        var (targetKind, ids) = request.Target switch
        {
            BindingTarget target => ("binding", new[] { target.BindingId.ToString("D") }),
            ProjectInitializationTarget target => ("projectInitialization", new[] { target.BindingId.ToString("D") }),
            ScriptTarget target => ("script", new[] { target.ScriptId.ToString("D") }),
            ScriptUserTarget target => ("scriptUser", new[] { target.ScriptId.ToString("D"), target.UserId.ToString("D") }),
            QueueTarget target => ("queue", new[] { target.QueueId.ToString("D") }),
            _ => throw new ExecutionSelectionException("execution_selection_request_invalid")
        };
        return BoundedJson.Serialize(new { operationKind = "execution.start", targetKind, ids,
            expectedCatalogRevision = request.ExpectedCatalogRevision, expectedSettingsRevision = request.ExpectedSettingsRevision }, null);
    }

    internal static ExecutionSelectionRequest Decode(ReadOnlyMemory<byte> bytes)
    {
        using var json = StrictJson.Parse(bytes);
        var root = json.RootElement;
        if (root.ValueKind != System.Text.Json.JsonValueKind.Object ||
            root.EnumerateObject().Select(item => item.Name).Order(StringComparer.Ordinal).SequenceEqual(
                new[] { "expectedCatalogRevision", "expectedSettingsRevision", "ids", "operationKind", "targetKind" }.Order(StringComparer.Ordinal)) != true ||
            root.GetProperty("operationKind").GetString() != "execution.start") throw Invalid();
        var ids = root.GetProperty("ids").EnumerateArray().Select(item =>
        {
            var text = item.GetString();
            if (!Guid.TryParseExact(text, "D", out var value) || value == Guid.Empty || value.ToString("D") != text) throw Invalid();
            return value;
        }).ToArray();
        ExecutionTarget target = root.GetProperty("targetKind").GetString() switch
        {
            "binding" when ids.Length == 1 => new BindingTarget(ids[0]),
            "projectInitialization" when ids.Length == 1 => new ProjectInitializationTarget(ids[0]),
            "script" when ids.Length == 1 => new ScriptTarget(ids[0]),
            "scriptUser" when ids.Length == 2 => new ScriptUserTarget(ids[0], ids[1]),
            "queue" when ids.Length == 1 => new QueueTarget(ids[0]),
            _ => throw Invalid()
        };
        var request = ExecutionSelectionPolicy.FreezeRequest(new(target,
            root.GetProperty("expectedCatalogRevision").GetInt64(), root.GetProperty("expectedSettingsRevision").GetInt64()), null);
        using var expected = StrictJson.Parse(Encode(request));
        if (!System.Text.Json.JsonElement.DeepEquals(root, expected.RootElement)) throw Invalid();
        return request;
    }

    private static IOException Invalid() => new("execution_start_source_unbound");
}
