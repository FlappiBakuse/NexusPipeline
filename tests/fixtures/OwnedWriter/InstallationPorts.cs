using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Settings;

internal sealed class InstallationPorts : IAsyncDisposable
{
    private readonly PersistentScheduleService _scheduling;
    private readonly SecretFieldService _secrets;
    private readonly SecretAccessPolicy _authorization;
    private readonly ExtensionStoreNetwork _network;

    internal InstallationPorts(RuntimeInstance instance, NexusStateDatabase database, InstanceLease lease,
        ResourceLeaseManager resources, HostLifecycle lifecycle, RecoveryIndex recovery, ContractReader contracts)
    {
        var execution = new ExecutionAdmissionService(instance, database, contracts, lease, resources, recovery, new(), new(5, 6, 7), null, null, null, null);
        _scheduling = new(instance, database, lease, resources, lifecycle, recovery, execution, null, null, null);
        _secrets = new(instance, database, lease, resources, recovery, contracts);
        _authorization = new(instance, database, lease, resources);
        _network = new(instance, database, lease, resources, () => new HostSettingsStore(database).Read().Values.Proxy, _secrets);
    }

    internal InstalledPortDependencies Dependencies(ExecutionLiveMedia? media) =>
        new(_scheduling, _secrets, _authorization, media?.Previews, media, media, _network.CreateClient, null, null, null);

    public ValueTask DisposeAsync() => new(_scheduling.StopAsync());
}
