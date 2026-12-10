using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

public sealed partial class DebugModeTests
{
    [Fact]
    public async Task SimulatedNotificationTestsFinishOfflineAndUpdateTheDeliveryTrend()
    {
        var instance = NewInstance();
        _ = Enable(instance);
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = ExecutionClient(address);
            var pid = await ExecutionHostPid(client);
            await Switch(client, instance, pid, "light");
            using var catalog = await Json(client, "/control/v1/notifications");
            var revision = catalog.RootElement.GetProperty("revision").GetInt64();
            var tasks = catalog.RootElement.GetProperty("tasks");
            var operations = new List<Guid>();
            foreach (var (index, state) in new[] { (0, "succeeded"), (1, "failed"), (3, "succeeded") })
            {
                var task = tasks[index];
                var taskId = task.GetProperty("id").GetGuid();
                var operationId = Guid.NewGuid();
                operations.Add(operationId);
                var countField = state == "failed" ? "failed" : "succeeded";
                var baseline = await DeliveryCount(client, taskId, countField);
                var command = new
                {
                    format = "nexus.control.notification-command", version = 1, action = "test", operationId,
                    expectedCatalogRevision = revision, taskId, expectedTaskRevision = task.GetProperty("revision").GetInt64()
                };
                using (var accepted = await PostPlugin(client, "/control/v1/notifications/test", command))
                    Assert.True(accepted.RootElement.GetProperty("isNew").GetBoolean());
                using (var result = await Json(client, $"/control/v1/notifications/test/{operationId}"))
                {
                    Assert.Equal(operationId, result.RootElement.GetProperty("operationId").GetGuid());
                    Assert.Equal(taskId, result.RootElement.GetProperty("taskId").GetGuid());
                    Assert.Equal(state, result.RootElement.GetProperty("state").GetString());
                    Assert.True(result.RootElement.GetProperty("isSimulated").GetBoolean());
                    Assert.Equal(JsonValueKind.Null, result.RootElement.GetProperty("protocolStatusCode").ValueKind);
                }
                using (var replay = await PostPlugin(client, "/control/v1/notifications/test", command))
                    Assert.False(replay.RootElement.GetProperty("isNew").GetBoolean());
                Assert.Equal(baseline + 1, await DeliveryCount(client, taskId, countField));
            }
            using (var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true))
            {
                Assert.Equal(56L, DatabaseConnections.Scalar(connection, "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name NOT LIKE 'sqlite_%';"));
                Assert.Equal(0L, DatabaseConnections.Scalar(connection, "SELECT count(*) FROM notification_deliveries WHERE status IN ('Pending','Sending');"));
                Assert.Equal(1L, DatabaseConnections.Scalar(connection, "SELECT count(*) FROM notification_deliveries WHERE last_error='notification_debug_delivery_rejected';"));
            }
            await Switch(client, instance, pid, "off");
            foreach (var operation in operations) await AssertMissing(client, $"/control/v1/notifications/test/{operation}");
        });
    }

    [Fact]
    public async Task SimulatedRunArchivesOneOfflineDeliveryAndIncrementsTheTrend()
    {
        var instance = NewInstance();
        var coordinator = Enable(instance);
        Guid archivedRun = default, selectedBinding = default;
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = ExecutionClient(address);
            await Switch(client, instance, await ExecutionHostPid(client), "light");
            using var catalog = await Json(client, "/control/v1/notifications");
            var taskId = catalog.RootElement.GetProperty("tasks")[0].GetProperty("id").GetGuid();
            var before = await DeliveryCount(client, taskId, "succeeded");
            var fixture = await ExecutionFixture(client);
            selectedBinding = fixture.Binding;
            using var automation = await Json(client, "/control/v1/automation");
            var saved = Assert.Single(automation.RootElement.GetProperty("bundle").GetProperty("bindings").EnumerateArray(),
                binding => binding.GetProperty("id").GetGuid() == fixture.Binding);
            var binding = JsonNode.Parse(saved.GetRawText())!.AsObject();
            binding["notifyEnabled"] = true;
            binding["notificationTaskIds"] = new JsonArray(JsonValue.Create(taskId));
            using (await PostPlugin(client, "/control/v1/automation/change", new
            {
                format = "nexus.control.automation-change", version = 1, operationId = Guid.NewGuid(),
                expectedCatalogRevision = fixture.Catalog,
                roots = Array.Empty<object>(), scripts = Array.Empty<object>(), users = Array.Empty<object>(),
                queues = Array.Empty<object>(), schedules = Array.Empty<object>(), removed = Array.Empty<object>(),
                bindings = new[] { new { expectedRevision = 1, value = binding } }
            })) { }

            using (await PostPlugin(client, "/control/v1/debug/running", new { executionSpeed = "instant", executionOutcome = "succeed" })) { }
            var selection = Selection(await ExecutionFixture(client), new { kind = "binding", bindingId = fixture.Binding });
            var (operation, run, _) = await StartExecution(client, selection);
            archivedRun = run;
            await WaitForState(client, $"{Operations}/{operation}", item => item.GetProperty("status").GetString() == "completed");
            using (var replay = await PostExecution(client, $"{Execution}/start/{operation}", selection))
                Assert.False(replay.RootElement.GetProperty("acceptance").GetProperty("isNew").GetBoolean());
            using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
            using var deliveries = DatabaseConnections.Command(connection, null,
                "SELECT count(*) FROM notification_deliveries WHERE run_id=$0;", run.ToString("D"));
            Assert.Equal(1L, deliveries.ExecuteScalar());
            using var offline = DatabaseConnections.Command(connection, null, """
                SELECT count(*) FROM notification_deliveries WHERE run_id=$0 AND source_operation_id=$1 AND task_id=$2
                    AND status='Succeeded' AND attempts=1 AND protocol_status IS NULL AND next_attempt_at IS NULL;
                """, run.ToString("D"), operation.ToString("D"), taskId.ToString("D"));
            Assert.Equal(1L, offline.ExecuteScalar());
            Assert.Equal(before + 1, await DeliveryCount(client, taskId, "succeeded"));
        });

        using var lease = InstanceLease.Acquire(instance, new());
        lease.BindDebugSession(coordinator.PrepareBeforeStartup(lease, installing: false));
        var database = RuntimeStorage.Initialize(instance, lease);
        var summary = RunSummaryArchive.ReadIndexed(instance, archivedRun)!;
        var savedBinding = new AutomationDefinitionStore(database).Read().Bindings.Single(binding => binding.Id == selectedBinding);
        new DebugExecutionOperations(instance, database).Complete(summary, RunSummaryArchive.Publish(instance, summary),
            NotificationRoutingPolicy.Select(null, [savedBinding]));
        using var reader = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        using var count = DatabaseConnections.Command(reader, null,
            "SELECT count(*) FROM notification_deliveries WHERE run_id=$0;", archivedRun.ToString("D"));
        Assert.Equal(1L, count.ExecuteScalar());
    }

    private static async Task<long> DeliveryCount(HttpClient client, Guid id, string field)
    {
        using var trend = await Json(client, $"/control/v1/notifications/summary/days?taskIds={id}");
        Assert.Equal(15, trend.RootElement.GetProperty("dates").GetArrayLength());
        var item = Assert.Single(trend.RootElement.GetProperty("items").EnumerateArray());
        Assert.Equal(id, item.GetProperty("taskId").GetGuid());
        return item.GetProperty(field).EnumerateArray().Sum(value => value.GetInt64());
    }
}
