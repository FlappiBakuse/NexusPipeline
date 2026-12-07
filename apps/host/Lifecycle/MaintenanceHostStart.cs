using System.Runtime.Versioning;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Host.Lifecycle;

[SupportedOSPlatform("windows")]
internal static class MaintenanceHostStart
{
    internal static async Task<int> RunAsync(string[] args)
    {
        RuntimeInstance? instance = null;
        var operation = Guid.Empty;
        try
        {
            var entry = MaintenanceEntry.Parse(args, "maintenance-start");
            operation = entry.OperationId;
            if (!MaintenanceEntry.SamePath(PhysicalPathPolicy.RuntimeProcessPath(),
                    PathGuard.Resolve(entry.InstalledRoot, ApplicationTree.HostEntry))) throw MaintenanceEntry.Invalid();
            var contracts = new ContractReader();
            instance = new InstanceRoot(contracts).OpenExisting(entry.RuntimeRoot);
            var updates = new UpdateOperations(NexusStateDatabase.ObserveMaintenancePeer(instance));
            var update = entry.RequireOperation(updates, HostUpdateState.Starting, HostUpdateState.Completed);
            var worker = HostPayloadExchange.WorkerDirectory(entry.InstalledRoot, update);
            using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75)))
            using (var pipe = entry.Connect())
            {
                await pipe.ConnectAsync(deadline.Token);
                using var helper = MaintenanceEntry.BindPeer(UpdateWindowPipe.ServerProcess(pipe),
                    PathGuard.Resolve(worker, ApplicationTree.HostEntry));
#if NEXUS_TEST_HOST
                if (update.State == HostUpdateState.Starting) HostUpdateTrust.RequireCandidateStartup(update.Version);
#endif
                await MaintenanceEntry.SignalAsync(pipe, deadline.Token);
                await MaintenanceEntry.ExpectSignalAsync(pipe, deadline.Token);
                await helper.WaitForExitAsync(deadline.Token);
            }
            using var lease = InstanceLease.Acquire(instance, contracts);
            return await NexusPipeline.Host.Desktop.DesktopStartup.RunAsync(instance.RuntimeRoot, null,
                startupLease: lease, maintenanceRestart: true, resumeWindow: update.Window, nativeClientProcessId: null,
                launchDesktop: false, installationBundle: null, showStartupProgress: false);
        }
        catch (Exception error) when (UpdateWindowPipe.IsFailure(error))
        {
            MaintenanceDiagnostic.Record(instance, operation, "startup", "failed", error, null, 1);
            return 1;
        }
    }
}
