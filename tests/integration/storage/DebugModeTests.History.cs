using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

public sealed partial class DebugModeTests
{
    private static void AssertSimulationTaskContract(ExecutionTaskView[] tasks)
    {
        Assert.All(tasks, task => Assert.Contains(task.State, new[] { "succeeded", "partial", "failed", "unknown", "running", "pending" }));
        Assert.Contains(tasks, task => task.IsSelected && task.State == "succeeded" && task.CompletionKind == "satisfied");
        var unselected = tasks.Where(task => !task.IsSelected).ToArray();
        Assert.NotEmpty(unselected);
        Assert.All(unselected, task =>
        {
            Assert.Equal("unknown", task.State);
            Assert.Null(task.CompletionKind);
        });
    }

    private static void AssertSimulationInventory(RuntimeInstance instance, NexusStateDatabase database,
        SqliteConnection connection, RunSummary[] summaries)
    {
        var attempts = (long)summaries.Sum(summary => summary.Attempts.Count);
        foreach (var table in new[] { "attempt_receipts", "run_log_files", "run_images" })
            Assert.Equal(attempts, DatabaseConnections.Scalar(connection, $"SELECT count(*) FROM {table};"));
        Assert.Equal(0L, DatabaseConnections.Scalar(connection, "SELECT count(*) FROM operations WHERE execution_history_pending=1;"));
        Assert.Equal(0L, DatabaseConnections.Scalar(connection, "SELECT count(*) FROM operations WHERE execution_run_id IS NOT NULL;"));
        DatabaseInspector.VerifyIntegrity(connection, null);
        LogCatalogInventory.VerifyCatalog(database);
        var doctor = new RuntimeDoctor(instance, database, new RecoveryIndex(), null);
        Assert.Equal(attempts, doctor.ReadCounts().Attempts);
        Assert.Equal(attempts, doctor.ReadControlSnapshot().Counts.Attempts);

        using var transaction = DatabaseConnections.BeginRead(connection);
        var archived = summaries[^1].Attempts[^1].Receipt!;
        var stored = Assert.IsType<NexusPipeline.Core.Execution.AttemptReceipt>(
            AttemptReceiptStore.ReadInside(connection, transaction, archived.Facts.AttemptId));
        Assert.Equal(archived, stored);
        var journal = OperationRecoveryStore.ReadJournalInside(connection, transaction, stored.JournalId);
        Assert.Equal(stored.OperationId, journal.OperationId);
        Assert.Equal(JournalPhase.Committed, journal.Phase);
        Assert.Equal(stored.PlanDigest, journal.PlanDigest);
        var plan = RuntimePayloadStore.PlanReference(instance, journal.PlanPath, journal.PlanDigest);
        new RuntimePayloadStore(instance, new()).Verify(plan);
    }

    private static async Task AssertAccountSummaries(HttpClient client, JsonElement projection, bool hasActive)
    {
        using var summary = await Json(client, "/control/v1/automation/users/summary");
        var root = summary.RootElement;
        Assert.Equal(projection.GetProperty("revision").GetInt64(), root.GetProperty("progressRevision").GetInt64());
        var active = root.GetProperty("items").EnumerateArray().Where(user => user.GetProperty("activeCount").GetInt32() > 0).ToArray();
        if (!hasActive) { Assert.Empty(active); return; }
        var run = Assert.Single(projection.GetProperty("items").EnumerateArray());
        var step = Assert.Single(run.GetProperty("steps").EnumerateArray(), item => item.GetProperty("phase").GetString() == "running");
        var account = Assert.Single(active);
        Assert.Equal(step.GetProperty("userId").GetGuid(), account.GetProperty("userId").GetGuid());
        Assert.Equal(1, account.GetProperty("activeCount").GetInt32());
    }
}
