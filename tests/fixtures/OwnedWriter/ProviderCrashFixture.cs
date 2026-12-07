using NexusPipeline.StorageTests;
using NexusPipeline.Platform.Composition;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Storage.Sqlite;

[SupportedOSPlatform("windows")]
internal static class ProviderCrashFixture
{
    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is not [var inputPath, var report]) return 2;
        OwnedFixtureEvidence.RequirePath(inputPath); OwnedFixtureEvidence.RequirePath(report);
        try
        {
            using var input = StrictJson.Parse(File.ReadAllBytes(inputPath)); var value = input.RootElement;
            var runtime = value.GetProperty("runtimeRoot").GetString()!; OwnedFixtureEvidence.RequirePath(runtime);
            var archive = value.GetProperty("archive").GetString()!; OwnedFixtureEvidence.RequirePath(archive);
            var deployed = value.GetProperty("deployed").GetString()!; OwnedFixtureEvidence.RequirePath(deployed);
            var marker = value.GetProperty("marker").GetString()!; OwnedFixtureEvidence.RequirePath(marker);
            var point = value.GetProperty("point").GetString();
            if (point is not ("running" or "collected" or "committed" or "RetentionPrepared" or "HandoffApplied")) throw new IOException("fixture_provider_crash_point_invalid");
            var instance = new InstanceRoot(new()).OpenExisting(runtime);
            using var lease = InstanceLease.Acquire(instance, new());
            var database = NexusStateDatabase.OpenExisting(instance, Path.Combine(Path.GetDirectoryName(inputPath)!, "owner-diagnostics"),
                new DomainDatabaseInspection(instance, new()), null);
            var payloadRoots = new PayloadApplyRoots(Path.GetDirectoryName(inputPath)!, Path.Combine(runtime, "extensions"));
            var index = RuntimeOperationRecovery.Recover(instance, new(), database, lease, payloadRoots);
            var resources = new ResourceLeaseManager(new HostLifecycle(index, TimeProvider.System)); var inbox = new ExecutionAdmissionInbox();
            var registry = new ExecutionProviderRegistry(); await using var scope = new ExtensionScope("provider-fixture");
            var package = VerifiedProviderPackage.VerifyControlled(archive, deployed, "provider-fixture", new());
            await new ExecutionRegistrationPort(scope, package, registry, null).RegisterAsync(default); scope.Publish();
            var service = new ExecutionAdmissionService(instance, database, new(), lease, resources, index, inbox, new(15, 15, 15),
                null, null, null, registry);
            var operation = value.GetProperty("operationId").GetGuid();
            service.Start(operation, "provider-runtime-fixture", new(new BindingTarget(value.GetProperty("bindingId").GetGuid()),
                value.GetProperty("catalogRevision").GetInt64(), value.GetProperty("settingsRevision").GetInt64()), DateTimeOffset.UtcNow);
            var accepted = inbox.Take(operation) ?? throw new IOException("fixture_provider_admission_missing");
            var barrier = point is "RetentionPrepared" or "HandoffApplied" ? new Barrier(instance, database, point, report) : null;
            var session = new AttemptRuntimeSession(instance, database, new(), lease, resources, index, accepted, barrier, null, null, null, null, null);
            session.PrepareConfigurationGroups(); var stepId = session.StepIds.Single(); session.PrepareNextStep(stepId);
            session.EnterEffect(stepId);
            var running = session.ExecuteStepAsync(stepId, CancellationToken.None);
            if (barrier is not null) { _ = await running; throw new IOException("fixture_provider_boundary_not_reached"); }
            if (point is "collected" or "committed")
            {
                if (await running is not null) throw new IOException("fixture_provider_stopped_early");
                await session.CollectStepAsync(stepId);
                if (point is "committed")
                {
                    await session.RestoreStepAsync(stepId);
                    session.FreezeDispatch(ExecutionStopReason.Completed);
                    await session.CollectRemainingAsync(); session.CloseUndispatched(); session.MarkApplied();
                    await session.RestoreRemainingAsync(ExecutionStopReason.Completed);
                    _ = session.Commit(ExecutionStopReason.Completed); session.Dispose();

                }
            }
            else
            {
                var timer = Stopwatch.StartNew();
                while (!File.Exists(marker) && timer.Elapsed < TimeSpan.FromSeconds(30))
                {
                    if (running.IsCompleted) throw new IOException("fixture_provider_not_running");
                    await Task.Delay(20);
                }
                if (!File.Exists(marker)) throw new IOException("fixture_provider_marker_missing");
            }
            Publish(instance, database, accepted.Receipt.JournalId, point!, report);
            await Task.Delay(Timeout.InfiniteTimeSpan); GC.KeepAlive(session); return 0;
        }
        catch (Exception error)
        {
            if (!File.Exists(report)) OwnedFixtureEvidence.WriteReport(report, new { status = "refused", code = error.Message, type = error.GetType().FullName });
            return 1;
        }
    }

    private static void Publish(RuntimeInstance instance, NexusStateDatabase database, Guid parent, string point, string report)
    {
        var state = AttemptWriterState.Read(instance, database, new(), parent);
        var job = state.Steps.Single(); var binding = StepResultCodec.Binding(state.Latest.Root, job);
        var root = new StepEvidenceReader(instance, database, new()).Context(binding, "process").Root
            ?? throw new IOException("fixture_provider_root_missing");
        OwnedFixtureEvidence.WriteReport(report + ".prepared", new { status = "faultReady", point, binding, root,
            journalId = state.Journal.JournalId, attemptId = state.Attempt.AttemptId,
            sqlRevision = state.Journal.Revision, physicalRevision = state.Latest.Revision, ownerProcessId = Environment.ProcessId });
        File.Move(report + ".prepared", report);
    }



    private sealed class Barrier(RuntimeInstance instance, NexusStateDatabase database, string expected, string report) : ITargetPersistenceObserver
    {
        public void Reached(TargetPersistencePoint point, ExecutionTargetBinding binding) { }
        public void Reached(TargetPersistencePoint point, ProviderLauncherBinding binding)
        {
            if (point.ToString() != expected) return;
            Publish(instance, database, binding.ParentJournalId, expected, report);
            using var wait = new ManualResetEventSlim(); wait.Wait();
        }
    }
}
