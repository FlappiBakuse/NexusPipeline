using System.Runtime.Versioning;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Storage.Automation;
using NexusPipeline.Platform.Storage;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class DeclarationStorageTests
{
    [Fact(DisplayName = "Definition Files Persist All Adapter Access And Reject Incomplete Stored Declarations")]
    public void PersistsAdapterDeclarations()
    {
        using var fixture = new PlanBuilderFixture(saveConfigurations: false, otherExtensionId: "bettergi");
        var before = fixture.Definitions.Read();
        var completion = new ConfigurationSelector([new ConfigurationProperty("CompletionAction")]);
        var script = before.Scripts.Single(item => item.Id == fixture.OtherScriptId) with
        {
            ConfigurationPaths = before.Scripts.Single(item => item.Id == fixture.ScriptId).ConfigurationPaths,
            AdapterResources = [new("one-dragon", 0, "", 1, ConfigurationSyntax.Json,
                new([new(completion, false)], [new(completion, false)], [new([new ConfigurationProperty("TaskDefinitions")])]))]
        };
        var change = new AutomationChanges(before.Revision, [], [script], [], [], [], [], []);
        fixture.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "adapter-declaration-test", change), change, DateTimeOffset.UtcNow);
        var actual = Assert.Single(fixture.Definitions.Read().Scripts.Single(item => item.Id == fixture.OtherScriptId).AdapterResources);
        Assert.Equal("one-dragon", actual.ResourceId); Assert.Equal(ConfigurationSyntax.Json, actual.Syntax);
        Assert.False(Assert.Single(actual.Access.Write).Descendants);
        Assert.Equal("TaskDefinitions", Assert.IsType<ConfigurationProperty>(Assert.Single(Assert.Single(actual.Access.Protected).Steps)).Name);
        var path = Path.Combine(new RuntimeLayout(fixture.Instance).Config, "scripts.json");
        var scripts = JsonNode.Parse(File.ReadAllText(path))!.AsArray();
        var saved = scripts.Single(item => item!["id"]!.GetValue<Guid>() == script.Id)!;
        Assert.True(saved["adapterResources"]![0]!["access"]!.AsObject().Remove("protected"));
        File.WriteAllText(path, scripts.ToJsonString());
        Assert.Throws<IOException>(() => fixture.Definitions.Read());
    }
}
