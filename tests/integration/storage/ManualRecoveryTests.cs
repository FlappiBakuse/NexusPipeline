using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ManualRecoveryTests
{
    [Theory(DisplayName = "A Manual Run Requires Complete Actual Writer Stop Evidence And Never Automatically Replays An Interrupted Callback")]
    [InlineData("accepted", false)]
    [InlineData("begun", false)]
    [InlineData("accepted", true)]
    [InlineData("begun", true)]
    public async Task RequiresStoppedWriter(string phase, bool startup)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "manual-recovery-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root); var reportPath = Path.Combine(root, "fault.json");
        using var owner = new OwnedCrashProcess();
        _ = owner.Start(["manual-work", root, phase, reportPath], root, Guid.NewGuid(), Guid.NewGuid(), Path.Combine(root, "native.json"));
        var report = await OwnedCrashProcess.ReadReportAsync(reportPath);
        Assert.Equal("faultReady", report.GetProperty("status").GetString());
        var instance = report.GetProperty("instance").Deserialize<RuntimeInstance>()!;
        var operation = report.GetProperty("operationId").GetGuid(); var task = report.GetProperty("taskId").GetGuid();
        var database = NexusStateDatabase.OpenExisting(instance, Path.Combine(root, "inspection"), null, null);
        ManualWorkState? pending = null;
        PluginWorkRuns.VisitManual(instance, database, new(), state => pending = state);
        Assert.NotNull(pending); Assert.Null(pending.Result);
        Assert.Equal(WriterState.Running, WriterStopEvidence.ObserveProcess(pending.Source.Document.Creator.Process));
        var before = File.ReadAllBytes(database.DatabasePath);
        Assert.Equal("manual_work_owner_unconfirmed", Assert.Throws<IOException>(() => NexusStateDatabase.OpenExisting(instance,
            Path.Combine(root, "live-startup"), new JournalStartupAdmission(instance, new(), null, null, null), null)).Message);
        Assert.Equal(before, File.ReadAllBytes(database.DatabasePath));
        Assert.True((await owner.StopAsync()).CompleteJobStopped);
        Assert.Equal(WriterState.Stopped, WriterStopEvidence.ObserveProcess(pending.Source.Document.Creator.Process));
        using var lease = InstanceLease.Acquire(instance, new());
        database = NexusStateDatabase.OpenExisting(instance, Path.Combine(root, "stopped-startup"), new JournalStartupAdmission(instance, new(), null, null, null), null);
        var index = new StartupJournalRecovery(instance, new(), database,
            new(Path.Combine(root, "host"), Path.Combine(instance.RuntimeRoot, "extensions")), null).Recover(lease);
        var lifecycle = new HostLifecycle(index, TimeProvider.System);
        var resources = new ResourceLeaseManager(lifecycle);
        if (startup)
        {
            var execution = new ExecutionAdmissionService(instance, database, new(), lease, resources, index, new(), new(5, 6, 7), null, null, null, null);
            lease.BindDatabase(database);
            var scheduling = new PersistentScheduleService(instance, database, lease, resources, lifecycle, index, execution, null, null, null);
            Assert.Null(scheduling.FailureCode);
        }
        var store = new ManualWorkStore(instance, database, lease, resources, new(), TimeProvider.System);
        if (!startup) Assert.True(store.ReconcilePriorOwners());
        var recovered = store.Lookup(operation, "fixture:caller", "fixture", "tasks", task, 7)!;
        Assert.Equal(phase == "accepted" ? "notStarted" : "unknown", recovered.Result!.Completion);
        Assert.Null(recovered.Result.Returned); Assert.Null(recovered.Result.FinalConsumedMilliseconds);
        var original = recovered.ResultReference;
        Assert.True(store.ReconcilePriorOwners());
        Assert.Equal(original, store.Lookup(operation, "fixture:caller", "fixture", "tasks", task, 7)!.ResultReference);
        lease.Dispose();
        await lease.WhenExecutionPublicationsReleased;
        _ = NexusStateDatabase.OpenExisting(instance, Path.Combine(root, "reconciled-startup"), new JournalStartupAdmission(instance, new(), null, null, null), null);
    }
}
