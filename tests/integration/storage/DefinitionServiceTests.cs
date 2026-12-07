using NexusPipeline.Core.Automation;
using NexusPipeline.Platform.Automation;
using System.Runtime.Versioning;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class DefinitionServiceTests
{
    [Fact(DisplayName = "An Expired Instance Lease Cannot Authorize A Separate Definition Service")]
    public void RequiresLiveLease()
    {
        using var fixture = new ExecutionAdmissionFixture(saved: false);
        var changes = AutomationDefinitionSeed.Create(Path.Combine(fixture.Source.Root, "unaccepted"));
        fixture.Source.Lease.Dispose();
        Assert.Throws<IOException>(() => Service(fixture).Change(AutomationDefinitionStore.Identity(Guid.NewGuid(), "fixture", changes), changes, DateTimeOffset.UtcNow));
        Assert.DoesNotContain(fixture.Source.Definitions.Read().Scripts, script => changes.Scripts.Any(item => item.Id == script.Id));
    }

    [Fact(DisplayName = "A Stale Definition Command Releases Its Lease And Does Not Invalidate An Unchanged Recovery Projection")]
    public void ReleasesStaleAdmission()
    {
        using var fixture = new ExecutionAdmissionFixture(saved: false);
        var service = Service(fixture);
        var catalog = service.Read();
        var changes = new AutomationChanges(catalog.Revision - 1, [], [catalog.Scripts[0] with { Name = "Changed" }], [], [], [], [], []);
        var id = Guid.NewGuid();
        Assert.Throws<AutomationConflictException>(() => service.Change(AutomationDefinitionStore.Identity(id, "fixture", changes), changes, DateTimeOffset.UtcNow));
        Assert.True(fixture.Index.Current.IsReady);
        Assert.Empty(fixture.Index.Current.Isolations);
        var current = changes with { ExpectedCatalogRevision = catalog.Revision };
        Assert.Equal(catalog.Revision + 1, service.Change(AutomationDefinitionStore.Identity(id, "fixture", current), current, DateTimeOffset.UtcNow).CatalogRevision);
    }

    private static AutomationDefinitionService Service(ExecutionAdmissionFixture fixture) =>
        new(fixture.Source.Instance, new(), fixture.Source.Database, fixture.Source.Lease, fixture.Resources, null);
}
