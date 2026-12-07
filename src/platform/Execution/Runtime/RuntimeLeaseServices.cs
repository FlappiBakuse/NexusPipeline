using NexusPipeline.Platform.Composition;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Sqlite;

namespace NexusPipeline.Platform.Execution;

internal sealed class RuntimeLeaseServices(InstanceLease lease) : IInstanceLeaseServices
{
    private readonly object _extensionGate = new();
    private ExtensionActivator? _extensionActivator;
    private ResourceLeaseManager? _extensionResources;
    private readonly AttemptReadRegistry _attemptReads = new();
    internal RunBudgetOwner RunBudgets { get; } = new(lease);
    internal LiveLogHub LiveLogs { get; } = new(lease);
    internal DebugSessionState? DebugSession { get; private set; }

    internal void BindDebugSession(DebugSessionState session)
    {
        lease.VerifyHeld(lease.Instance);
        if (DebugSession is not null) throw new IOException("debug_generation_already_bound");
        DebugSession = session;
    }

    public void Close()
    {
        _attemptReads.Dispose(); RunBudgets.Close(); LiveLogs.Close();
    }

    public IDisposable HoldPublicationReads() => AttemptPlanReadScope.HoldParents(lease.Instance, new(), _attemptReads);

    internal AttemptReadRegistry BindAttemptReads(NexusStateDatabase database)
    {
        lease.VerifyHeld(lease.Instance);
        if (database.InstanceId != lease.Instance.InstanceId || database.RuntimeRoot != lease.Instance.RuntimeRoot)
            throw new IOException("attempt_read_instance_unbound");
        database.AttemptReads = _attemptReads;
        database.RuntimeLease = lease;
        return _attemptReads;
    }

    internal void BindExtensionActivator(ExtensionActivator owner,
        ResourceLeaseManager resources)
    {
        lease.VerifyHeld(lease.Instance);
        lock (_extensionGate)
        {
            if (_extensionActivator is not null && (!ReferenceEquals(owner, _extensionActivator) ||
                !ReferenceEquals(resources, _extensionResources)))
                throw new IOException("extension_scope_inventory_already_bound");
            _extensionActivator = owner; _extensionResources = resources;
        }
    }

    internal void RequireExtensionActivator(ExtensionActivator owner,
        ResourceLeaseManager resources)
    {
        lease.VerifyHeld(lease.Instance);
        lock (_extensionGate)
            if (!ReferenceEquals(owner, _extensionActivator) || !ReferenceEquals(resources, _extensionResources))
                throw new IOException("extension_scope_inventory_unbound");
    }

    internal void ReleaseExtensionActivator(ExtensionActivator owner,
        ResourceLeaseManager resources)
    {
        lease.VerifyHeld(lease.Instance);
        lock (_extensionGate)
        {
            if (!ReferenceEquals(owner, _extensionActivator) || !ReferenceEquals(resources, _extensionResources))
                throw new IOException("extension_scope_inventory_unbound");
            _extensionActivator = null; _extensionResources = null;
        }
    }

    public void BeginGeneration(Action begin)
    {
        lease.VerifyHeld(lease.Instance);
        lock (_extensionGate)
        {
            if (_extensionActivator is not null || lease.ExecutionPublicationCount != 0)
                throw new IOException("service_generation_still_active");
            begin();
        }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    internal void RequireReplaceableNative(string extensionId, string targetPath)
    {
        lease.VerifyHeld(lease.Instance);
        lock (_extensionGate) _extensionActivator?.RequireReplaceableNative(extensionId);
        InstalledNativeSlot.RequireUnmappedTree(targetPath);
    }
}
