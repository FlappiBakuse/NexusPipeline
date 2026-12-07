using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Installation;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;

namespace NexusPipeline.Platform.Composition;

internal static class RuntimeStorageComposition
{
    // Every Platform entry point, including the installer and fixture executables, uses the same hooks.
    [ModuleInitializer]
    [SuppressMessage("Usage", "CA2255", Justification = "Platform owns runtime storage composition for all of its executable entry points.")]
    internal static void Register() => StorageRuntimeServices.Register(new(
        static instance => new RuntimeStateDatabaseHooks(instance),
        static (instance, lease) => OperatingSystem.IsWindows() ? RuntimeStorage.Initialize(instance, lease) : throw new PlatformNotSupportedException(),
        static lease => new RuntimeLeaseServices(lease),
        static root => { if (OperatingSystem.IsWindows()) InstallerRuntimeGate.RequireAvailable(root); },
        static caller => { if (OperatingSystem.IsWindows()) InstallerCheckpointStore.RequireCaller(caller); },
        ExtensionReceiptFiles.OpenPackage,
        static (connection, transaction, identity) =>
        {
            if (identity.Kind == "execution.start") ScheduleWaitingCapacity.RetireStart(connection, transaction, identity.OperationId);
        },
        ExecutionCancellationRows.RequireDispatchOpen,
        MaintenancePendingInventory.ActiveJournalIdsQuery));
}

internal static class RuntimeLeaseExtensions
{
    extension(InstanceLease lease)
    {
        private RuntimeLeaseServices Runtime => (RuntimeLeaseServices)lease.Services;
        internal RunBudgetOwner RunBudgets => lease.Runtime.RunBudgets;
        internal LiveLogHub LiveLogs => lease.Runtime.LiveLogs;
        internal bool IsSimulation => lease.Runtime.DebugSession?.IsSimulation == true;
        internal DebugProfile? ActiveDebugProfile => lease.Runtime.DebugSession?.ActiveProfile;
        internal void BindDebugSession(DebugSessionState session) => lease.Runtime.BindDebugSession(session);
        internal void RequireReal() => lease.Runtime.DebugSession?.RequireReal();
        internal AttemptReadRegistry BindAttemptReads(Storage.Sqlite.NexusStateDatabase database) => lease.Runtime.BindAttemptReads(database);
        internal void BindExtensionActivator(ExtensionActivator owner, ResourceLeaseManager resources) => lease.Runtime.BindExtensionActivator(owner, resources);
        internal void RequireExtensionActivator(ExtensionActivator owner, ResourceLeaseManager resources) => lease.Runtime.RequireExtensionActivator(owner, resources);
        internal void ReleaseExtensionActivator(ExtensionActivator owner, ResourceLeaseManager resources) => lease.Runtime.ReleaseExtensionActivator(owner, resources);

        [System.Runtime.Versioning.SupportedOSPlatform("windows")]
        internal void RequireReplaceableNative(string extensionId, string targetPath) => lease.Runtime.RequireReplaceableNative(extensionId, targetPath);
    }
}
