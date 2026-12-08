using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Settings;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class TransparentAutomationTests
{
    [Fact]
    public void PublishesAccountAndScriptRemovalsToTheirDependentFiles()
    {
        using var fixture = new PlanBuilderFixture(saveConfigurations: false);
        var path = new RuntimeLayout(fixture.Instance).Config;
        var catalog = fixture.Definitions.Read();
        Assert.Contains(fixture.UserA, Ids(path, "accounts.json"));
        Assert.Contains(fixture.BindingA, Ids(path, "bindings.json"));
        var account = catalog.Users.Single(item => item.Id == fixture.UserA);
        Commit(fixture, new(catalog.Revision, [], [], [], [], [], [],
            [new(AutomationDefinitionKind.User, account.Id, account.Revision)]));
        Assert.DoesNotContain(account.Id, Ids(path, "accounts.json"));
        Assert.DoesNotContain(fixture.BindingA, Ids(path, "bindings.json"));

        catalog = fixture.Definitions.Read();
        var script = catalog.Scripts.Single(item => item.Id == fixture.ScriptId);
        Commit(fixture, new(catalog.Revision, [], [], [], [], [], [],
            [new(AutomationDefinitionKind.Script, script.Id, script.Revision)]));
        Assert.DoesNotContain(script.Id, Ids(path, "scripts.json"));
        Assert.DoesNotContain(fixture.BindingB, Ids(path, "bindings.json"));
        using var queues = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(path, "queues.json")));
        var scripts = Assert.Single(queues.RootElement.EnumerateArray()).GetProperty("scriptIds");
        Assert.Equal(fixture.OtherScriptId, Assert.Single(scripts.EnumerateArray()).GetGuid());
    }

    private static Guid[] Ids(string path, string file)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(path, file)));
        return document.RootElement.EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ToArray();
    }

    private static void Commit(PlanBuilderFixture fixture, AutomationChanges changes) => fixture.Definitions.Commit(
        AutomationDefinitionStore.Identity(Guid.NewGuid(), "transparent-automation", changes), changes, PlanBuilderFixture.CreatedAt);
}
