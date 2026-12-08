using NexusPipeline.StorageTests;
using NexusPipeline.Platform.Composition;
using System.Diagnostics;
using System.Text.Json;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;

internal static class RunCrashFixture
{
    internal static async Task<int> RunAsync(string[] arguments)
    {
        if (arguments is not [var inputPath, var report]) return 2;
        OwnedFixtureEvidence.RequirePath(inputPath); OwnedFixtureEvidence.RequirePath(report);
        try
        {
            using var document = StrictJson.Parse(File.ReadAllBytes(inputPath)); var input = document.RootElement;
            var runtime = input.GetProperty("runtimeRoot").GetString()!; OwnedFixtureEvidence.RequirePath(runtime);
            var nativeReport = input.GetProperty("nativeReport").GetString()!; OwnedFixtureEvidence.RequirePath(nativeReport);
            var point = input.GetProperty("point").GetString()!;
            if (point is not ("sealed" or "restored" or "no-job"))
                throw new IOException("fixture_run_point_invalid");
            var request = input.GetProperty("request").Deserialize<ConfigurationRunRequest>()!;
            foreach (var resource in request.Resources) OwnedFixtureEvidence.RequirePath(resource.Target.TargetPath);
            var parent = input.GetProperty("parent").Deserialize<RunAttemptPlan>()!;
            var sessionId = input.GetProperty("sessionId").GetGuid(); var subject = input.GetProperty("subject").GetString()!;
            var owner = Guid.Parse(parent.OperationId); var instance = new InstanceRoot(new()).OpenExisting(runtime);
            using var lease = InstanceLease.Acquire(instance, new());
            var database = NexusStateDatabase.OpenExisting(instance, Path.Combine(Path.GetDirectoryName(inputPath)!, "run-owner-diagnostics"),
                new DomainDatabaseInspection(instance, new()), null);
            var index = RuntimeOperationRecovery.Recover(instance, new(), database, lease, new(Path.GetDirectoryName(inputPath)!, Path.Combine(runtime, "extensions")));
            var resources = new ResourceLeaseManager(new HostLifecycle(index, TimeProvider.System));
            var codec = new ExecutionPlanCodec(instance, new(), new(instance, new()));
            var reference = parent.ExecutionPlan;
            using var execution = codec.Freeze(codec.Read(new(reference.RelativePath, reference.SizeBytes, reference.Sha256)).ReadWire());
            var preparation = new ConfigurationRunPreparation(instance, database, new(), lease, resources);
            var stepId = execution.Plan.ReadWire().Steps[0].StepId;
            using var root = resources.TryAcquire(owner, preparation.Claims(execution.Plan, stepId, request)).Lease
                ?? throw new IOException("fixture_run_claims_rejected");
            using var prepared = preparation.Prepare(root, owner, execution.Plan, stepId, request, default);
            var children = prepared.Use(items => items.Select(item => item.Reference).OrderBy(item => item.RelativePath, StringComparer.Ordinal).ToArray());
            var expected = parent.ConfigurationPlans.Where(item => item.StepId == stepId)
                .Select(item => new BlobReference(item.Plan.RelativePath, item.Plan.SizeBytes, item.Plan.Sha256))
                .OrderBy(item => item.RelativePath, StringComparer.Ordinal).ToArray();
            if (!children.SequenceEqual(expected)) throw new IOException("fixture_run_child_references_changed");
            new RunAttemptAcceptance(instance, new(), database, null).Accept(new(owner, subject, new('b', 64), "fixture.run"), parent, DateTimeOffset.UtcNow);
            var store = new ConfigurationRunStore(instance, database, new()); var parentId = Guid.Parse(parent.JournalId);
            var session = store.Begin(ConfigurationRunStore.BeginIdentity(sessionId, subject, parentId, stepId, prepared), parentId, stepId, prepared, DateTimeOffset.UtcNow);
            if (point == "no-job") return await PauseAsync(report, point, session, children, 0, 0);
            return await ExecuteAsync(instance, database, lease, store, session, subject, point, nativeReport, report, children, prepared);
        }
        catch (Exception error)
        {
            if (!File.Exists(report)) OwnedFixtureEvidence.WriteReport(report, new { status = "refused", code = error.Message, type = error.GetType().FullName });
            return 1;
        }
    }

    private static async Task<int> ExecuteAsync(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease, ConfigurationRunStore store,
        ConfigurationRunStatus session, string subject, string point, string nativeReport, string report, BlobReference[] children,
        PreparedConfigurationRun prepared)
    {
        using var writer = ScriptConfigRunSession.OpenWriter(instance, database, new(), lease, session.SessionId, subject, null, false, out _);
        var backups = new ActiveRunBackups(instance, lease);
        prepared.Use(plans =>
        {
            backups.Preserve(prepared.RunId, plans.Select(item =>
                new ConfigurationBackupTarget(item.Plan.JournalId, item.Plan.TargetPath, item.Plan.Before.Snapshot.Shape)));
            return true;
        });
        foreach (var resource in session.Resources)
            ConfigurationRecoverySession.Install(instance, database, new(), resource.JournalId, default, backups);
        store.MarkRunning(session.SessionId, subject, 1);
        var root = writer.Start(); var ready = await WaitNativeAsync(nativeReport);
        if (root.ProcessId != ready.GetProperty("processId").GetInt32()) throw new IOException("fixture_run_root_unbound");
        var child = (await WaitNativeAsync(nativeReport + ".child")).GetProperty("processId").GetInt32();
        if (child == root.ProcessId) throw new IOException("fixture_run_child_unbound");
        await Task.Delay(TimeSpan.FromSeconds(15));
        var stopped = await writer.StopAsync(TimeSpan.FromSeconds(10));
        if (!stopped.WasExecuted) throw new IOException("fixture_run_was_not_executed");
        backups.RecordStoppedScene(prepared.RunId, stopped.Closure.JournalIds);
        session = store.Read(session.SessionId, subject)!;
        if (session.ClosedElapsedMilliseconds is not >= 15000) throw new IOException("fixture_run_duration_not_due");
        var recorder = new EditOutputRecorder(instance, database, new(), lease, null);
        foreach (var resource in session.Resources) recorder.Seal(resource.JournalId, stopped);
        if (point == "restored")
        {
            var first = session.Resources[0];
            if (ConfigurationRecoverySession.Restore(instance, database, new(), first.JournalId, backups: backups) != ConfigurationRecoveryResult.Restored)
                throw new IOException("fixture_run_restoration_failed");
        }
        return await PauseAsync(report, point, session, children, root.ProcessId, child);
    }

    private static async Task<JsonElement> WaitNativeAsync(string path)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(15))
        {
            if (File.Exists(path))
            {
                try { using var document = JsonDocument.Parse(File.ReadAllBytes(path)); return document.RootElement.Clone(); }
                catch (Exception error) when (error is IOException or JsonException) { }
            }
            await Task.Delay(20);
        }
        throw new IOException("fixture_run_writer_not_ready");
    }

    private static async Task<int> PauseAsync(string report, string point, ConfigurationRunStatus session, BlobReference[] children, int rootProcessId, int childProcessId)
    {
        OwnedFixtureEvidence.WriteReport(report, new { status = "faultReady", point, processId = Environment.ProcessId,
            sessionId = session.SessionId, elapsedMilliseconds = session.ClosedElapsedMilliseconds, rootProcessId, childProcessId, children });
        await Task.Delay(Timeout.InfiniteTimeSpan); return 0;
    }
}
