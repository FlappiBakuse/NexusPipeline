using NexusPipeline.Core.Automation;
using Xunit;

namespace NexusPipeline.CoreTests;

public sealed class EmulatorCatalogTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("com.example.game")]
    public void RejectsDeletingAnEmulatorWhileAResultingScriptReferencesIt(string? package)
    {
        var catalog = new ExecutionSelectionFixture().Catalog;
        var group = new EmulatorGroup(Guid.NewGuid(), 0, EmulatorVendor.Adb, "Devices", "", 0);
        var device = new ManagedEmulatorInstance(Guid.NewGuid(), group.Id, 0, "Remote device", "", 0,
            new(Endpoint: "192.0.2.12:5555"));
        var script = catalog.Scripts[0] with { Target = new(AutomationTargetKind.Android, true, 0, true,
            null, new(device.Id, 120, package)) };
        var registration = new AutomationChanges(catalog.Revision, [], [script], [], [], [], [], [])
            { EmulatorGroups = [group], EmulatorInstances = [device] };
        var registered = AutomationEdits.Apply(catalog, registration);
        var changes = new AutomationChanges(registered.Revision, [], [], [], [], [], [], []);
        foreach (var deletion in new[] { new RemoveAutomationDefinition(AutomationDefinitionKind.EmulatorGroup, group.Id, 1),
            new RemoveAutomationDefinition(AutomationDefinitionKind.EmulatorInstance, device.Id, 1) })
        {
            var blocked = Assert.Throws<EmulatorInUseException>(() => AutomationEdits.Apply(registered, changes with { Removed = [deletion] }));
            Assert.Equal(script.Id, Assert.Single(blocked.Scripts).Id);
        }
        var detached = registered.Scripts.Single(item => item.Id == script.Id) with { Target = null };
        var next = AutomationEdits.Apply(registered, changes with { Scripts = [detached],
            Removed = [new(AutomationDefinitionKind.EmulatorGroup, group.Id, 1)] });
        Assert.Empty(next.EmulatorInstances);
        Assert.Empty(next.EmulatorGroups);
    }

    [Fact]
    public void MergesDiscoveryWithoutRestoringExplicitRemovals()
    {
        var identity = new EmulatorIdentification("emulator-support", "vendors", @"C:\Emulators\MuMu", "61",
            new string('a', 64), new string('b', 64), "127.0.0.1:17316");
        var candidate = new DiscoveredEmulator(EmulatorVendor.Mumu, "MuMu vendor name", identity);
        var operation = new AutomationChanges(0, [], [], [], [], [], [], []) { MergeEmulators = [candidate] };
        var first = AutomationEdits.Apply(AutomationCatalog.Empty, operation);
        var instance = Assert.Single(first.EmulatorInstances);
        var renamed = AutomationEdits.Apply(first, operation with { ExpectedCatalogRevision = first.Revision, MergeEmulators = [],
            EmulatorInstances = [instance with { DisplayName = "Managed name", Remark = "My note", Order = 3 }] });
        var merged = AutomationEdits.Apply(renamed, operation with { ExpectedCatalogRevision = renamed.Revision });
        Assert.Equal(Assert.Single(renamed.EmulatorInstances), Assert.Single(merged.EmulatorInstances));
        var deleted = AutomationEdits.Apply(merged, operation with { ExpectedCatalogRevision = merged.Revision, MergeEmulators = [],
            Removed = [new(AutomationDefinitionKind.EmulatorInstance, instance.Id, renamed.EmulatorInstances[0].Revision)] });
        Assert.Empty(AutomationEdits.Apply(deleted, operation with { ExpectedCatalogRevision = deleted.Revision }).EmulatorInstances);
        Assert.Single(AutomationEdits.Apply(deleted, operation with
            { ExpectedCatalogRevision = deleted.Revision, RestoreRemovedEmulators = true }).EmulatorInstances);
    }
}
