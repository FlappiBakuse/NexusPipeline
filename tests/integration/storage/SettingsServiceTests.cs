using NexusPipeline.Platform.Composition;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Operations;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Testing;
using System.Runtime.Versioning;
using Xunit;

namespace NexusPipeline.StorageTests;

public sealed class SettingsServiceTests
{
    [Fact(DisplayName = "Only Committed Settings Are Published And Replaying An Older Save Does Not Rewind The Running View")]
    public void PublishesCommittedSettings()
    {
        using var fixture = Create();
        var first = new HostSettingsChange(0, HostSettings.Default with { HistoryRetentionDays = 20,
            Service = HostSettings.Default.Service with { WebPort = 60000 } });
        var identity = Identity(first);
        fixture.Service.Save(identity, first, DateTimeOffset.UtcNow);
        Assert.Equal(60000, fixture.Service.Read().Saved.Values.Service.WebPort);
        Assert.Equal(0, fixture.Service.Read().Effective.Service.WebPort);
        var second = new HostSettingsChange(1, first.Values with { HistoryRetentionDays = 40 });
        fixture.Service.Save(Identity(second), second, DateTimeOffset.UtcNow);
        Assert.False(fixture.Service.Save(identity, first, DateTimeOffset.UtcNow).IsNew);
        Assert.Equal(40, fixture.Service.Read().Effective.HistoryRetentionDays);
        var rejected = new HostSettingsChange(0, HostSettings.Default);
        Assert.Throws<HostSettingsException>(() => fixture.Service.Save(Identity(rejected), rejected, DateTimeOffset.UtcNow));
        Assert.Equal(2, fixture.Service.Read().Saved.Revision);
        Assert.Equal(2, new HostSettingsStore(fixture.Database).Read().Revision);
    }

    private static OperationIdentity Identity(HostSettingsChange change) => HostSettingsStore.Identity(Guid.NewGuid(), "fixture", change);

    private static Fixture Create()
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "settings-service-" + Guid.NewGuid().ToString("N"));
        var instance = new InstanceRoot(new()).OpenOrCreate(Path.Combine(root, "runtime"));
        var database = NexusStateDatabase.CreateFresh(instance, null);
        var lease = InstanceLease.Acquire(instance, new());
        try
        {
            var index = RuntimeOperationRecovery.Recover(instance, new(), database, lease, new(Path.Combine(root, "host"), Path.Combine(instance.RuntimeRoot, "extensions")));
            var lifecycle = new HostLifecycle(index, TimeProvider.System);
            var resources = new ResourceLeaseManager(lifecycle);
            var value = HostSettings.Default;
            var service = new HostSettingsService(instance, database, lease, resources,
                new(value.Desktop.Mode, value.Service, value.Updates.PluginSource, default), null);
            return new(database, lease, index, lifecycle, resources, service);
        }
        catch { lease.Dispose(); throw; }
    }

    private sealed record Fixture(NexusStateDatabase Database, InstanceLease Lease, RecoveryIndex Index, HostLifecycle Lifecycle,
        ResourceLeaseManager Resources, HostSettingsService Service) : IDisposable
    {
        public void Dispose() => Lease.Dispose();
    }
}
