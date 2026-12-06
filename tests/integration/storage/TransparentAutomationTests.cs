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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LoadsAndRepairsPersistedMixedQueue(bool remove)
    {
        using var fixture = new PlanBuilderFixture(saveConfigurations: false);
        var config = new RuntimeLayout(fixture.Instance).Config;
        var path = Path.Combine(config, "scripts.json");
        var documents = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsArray();
        documents.Single(row => row!["id"]!.GetValue<Guid>() == fixture.ScriptId)!["limits"]!["stallTimeoutSeconds"] = 0;
        File.WriteAllText(path, documents.ToJsonString());
        var current = fixture.Definitions.Read();
        var queue = Assert.Single(current.Queues);
        using var draft = fixture.Prepare(new NexusPipeline.Core.Execution.QueueTarget(queue.Id));
        Assert.Null(draft.ReadPlan());
        Assert.False(draft.Explanation.HasRunnable);
        Assert.True(draft.Explanation.HasBlockedItems);
        Assert.Equal("automation_queue_mixed_run_modes", draft.Explanation.ReasonCode);
        Assert.Equal("automation_queue_mixed_run_modes", Assert.Throws<AutomationDefinitionException>(() => Commit(fixture,
            new(current.Revision, [], [], [], [], [queue with { Name = "Still mixed" }], [], []))).Message);
        Assert.Equal(current.Revision, fixture.Definitions.Read().Revision);
        var user = current.Users[0];
        Commit(fixture, new(current.Revision, [], [], [user with { Name = "Unrelated edit" }], [], [], [], []));
        current = fixture.Definitions.Read();

        Commit(fixture, new(current.Revision, [], [], [], [], remove ? [] : [queue with { ScriptIds = [fixture.ScriptId] }], [],
            remove ? [new(AutomationDefinitionKind.Queue, queue.Id, queue.Revision)] : []));
        var repaired = fixture.Definitions.Read();
        if (remove) Assert.Empty(repaired.Queues);
        else Assert.Equal(fixture.ScriptId, Assert.Single(Assert.Single(repaired.Queues).ScriptIds));
    }

    [Fact]
    public void DetectsExternalAccountEditsAndRejectsAnOlderCatalogRevision()
    {
        using var fixture = new PlanBuilderFixture(saveConfigurations: false);
        var catalog = fixture.Definitions.Read();
        var path = Path.Combine(new RuntimeLayout(fixture.Instance).Config, "accounts.json");
        var time = File.GetLastWriteTimeUtc(path);
        var original = File.ReadAllText(path);
        File.WriteAllText(path, original.Replace("Same name", "New names", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(path, time);
        var account = catalog.Users.Single(item => item.Id == fixture.UserA);
        Assert.Throws<AutomationConflictException>(() => Commit(fixture,
            new(catalog.Revision, [], [], [account with { Name = "Stale" }], [], [], [], [])));
        Assert.Equal("New names", fixture.Definitions.Read().Users.Single(item => item.Id == account.Id).Name);
    }

    [Fact]
    public void RetriesAnAccountRemovalAfterAnEditorReleasesTheBindingsFile()
    {
        using var fixture = new PlanBuilderFixture(saveConfigurations: false);
        var directory = new RuntimeLayout(fixture.Instance).Config;
        var marker = Path.Combine(directory, ".commit-pending.json");
        var catalog = fixture.Definitions.Read();
        var account = catalog.Users.Single(item => item.Id == fixture.UserA);
        var change = new AutomationChanges(catalog.Revision, [], [], [], [], [], [],
            [new(AutomationDefinitionKind.User, account.Id, account.Revision)]);
        var operation = AutomationDefinitionStore.Identity(Guid.NewGuid(), "transparent-automation", change);
        using (var editor = new FileStream(Path.Combine(directory, "bindings.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Throws<AutomationConflictException>(() => fixture.Definitions.Commit(operation, change, PlanBuilderFixture.CreatedAt));
            Assert.False(File.Exists(marker));
            Assert.Contains(fixture.BindingA, Ids(directory, "bindings.json"));
            Assert.Contains(fixture.Definitions.Read().Users, item => item.Id == account.Id);
        }

        var reopened = new AutomationDefinitionStore(fixture.Database);
        Assert.True(reopened.Commit(operation, change, PlanBuilderFixture.CreatedAt).IsNew);
        var recovered = reopened.Read();
        Assert.DoesNotContain(recovered.Users, item => item.Id == account.Id);
        Assert.DoesNotContain(recovered.Bindings, item => item.Id == fixture.BindingA);
        Assert.Equal(catalog.Revision + 1, recovered.Revision);
        Assert.False(reopened.Commit(operation, change, PlanBuilderFixture.CreatedAt).IsNew);
        Assert.False(File.Exists(marker));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PreservesTheFileAtomicallyReplacedAfterConfigValidation(bool delete, bool sameContent)
    {
        using var fixture = new PlanBuilderFixture(saveConfigurations: false);
        var layout = new RuntimeLayout(fixture.Instance);
        var catalog = fixture.Definitions.Read();
        var script = catalog.Scripts.Single(item => item.Id == fixture.ScriptId) with
        {
            Judgement = new(AutomationJudgementLanguage.JavaScript, [], [], "original();")
        };
        Commit(fixture, new(catalog.Revision, [], [script], [], [], [], [], []));
        var path = Path.Combine(layout.Judgements, JudgementDocument.FileName(script, false));
        var original = File.ReadAllBytes(path);
        var originalIdentity = PhysicalObjectIdentity.Read(path);
        var external = sameContent ? original : "external();"u8.ToArray();
        var externalPath = path + ".external";
        File.WriteAllBytes(externalPath, external);
        File.SetLastWriteTimeUtc(externalPath, File.GetLastWriteTimeUtc(path));
        var identity = PhysicalObjectIdentity.Read(externalPath);
        Assert.NotEqual(originalIdentity, identity);
        using var config = new RuntimeConfigStore(fixture.Instance, watch: false,
            beforeCapture: () => File.Move(externalPath, path, overwrite: true));
        var prior = config.Read(true);
        var changes = new Dictionary<string, byte[]?> { ["judgements/" + Path.GetFileName(path)] = delete ? null : "candidate();"u8.ToArray() };
        if (delete)
        {
            changes["scripts.json"] = JsonSerializer.SerializeToUtf8Bytes(prior.Automation!.Scripts.Select(item => item.Id == script.Id
                ? item with { Judgement = new(AutomationJudgementLanguage.Keywords, [], [], null) } : item),
                AutomationRoutingDocument.DefinitionsJson);
        }
        var scriptsPath = Path.Combine(layout.Config, "scripts.json");
        var originalScripts = File.ReadAllBytes(scriptsPath);

        Assert.Throws<RuntimeConfigConflictException>(() => config.Save(prior.Revision, changes, false, default, null, false));

        Assert.Equal(external, File.ReadAllBytes(path));
        Assert.Equal(identity, PhysicalObjectIdentity.Read(path));
        Assert.Equal(originalScripts, File.ReadAllBytes(scriptsPath));
        Assert.False(File.Exists(Path.Combine(layout.Config, RuntimeConfigStore.PendingFile)));
    }

    [Fact]
    public void PublishesReadsAndRetiresJudgementFiles()
    {
        using var fixture = new PlanBuilderFixture(saveConfigurations: false);
        var layout = new RuntimeLayout(fixture.Instance);
        var catalog = fixture.Definitions.Read();
        var script = catalog.Scripts.Single(item => item.Id == fixture.ScriptId);
        const string initial = "function nexusJudge(input) { return { outcome: 'unverified' }; }";
        const string edited = "function nexusJudge(input) { return { outcome: 'failed' }; }";
        Commit(fixture, new(catalog.Revision, [], [script with { Name = "CON", Judgement = new(AutomationJudgementLanguage.JavaScript, [], [], initial) }],
            [], [], [], [], []));
        var js = Assert.Single(Directory.GetFiles(layout.Judgements, "*.js"));
        Assert.Equal("__10000000.js", Path.GetFileName(js));
        Assert.Equal(initial, File.ReadAllText(js));
        using (var documents = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(layout.Config, "scripts.json"))))
        {
            var judgement = documents.RootElement.EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == script.Id).GetProperty("judgement");
            Assert.Equal(Path.GetFileName(js), judgement.GetProperty("judgementScriptPath").GetString());
            Assert.DoesNotContain(initial, judgement.GetRawText(), StringComparison.Ordinal);
        }

        var prior = fixture.Definitions.Read();
        var beforeEdit = prior.Scripts.Single(item => item.Id == script.Id);
        File.WriteAllText(js, edited);
        Assert.Throws<AutomationConflictException>(() => Commit(fixture, new(prior.Revision, [],
            [beforeEdit with { Name = "Stale" }], [], [], [], [], [])));
        catalog = fixture.Definitions.Read();
        script = catalog.Scripts.Single(item => item.Id == script.Id);
        Assert.Equal(edited, script.Judgement.Script);
        const string python = "def nexus_judge(input):\n    return {'outcome': 'unverified'}\n";
        Commit(fixture, new(catalog.Revision, [], [script with { Judgement = new(AutomationJudgementLanguage.Python, [], [], python) }],
            [], [], [], [], []));
        Assert.False(File.Exists(js));
        var py = Assert.Single(Directory.GetFiles(layout.Judgements, "*.py"));
        Assert.Equal(python, File.ReadAllText(py));
        using var config = new RuntimeConfigStore(fixture.Instance, true, null);
        Assert.Empty(config.Read(true).Diagnostics);
        File.WriteAllBytes(py, [0xff]);
        Assert.True(SpinWait.SpinUntil(() => config.Read(refresh: false).Diagnostics.Any(item =>
            item.FileName == "scripts.json" && item.Code == "automation_judgement_source_invalid"), TimeSpan.FromSeconds(5)));
        File.WriteAllText(py, python);
        catalog = fixture.Definitions.Read();
        script = catalog.Scripts.Single(item => item.Id == script.Id);
        Assert.Equal(python, script.Judgement.Script);
        Commit(fixture, new(catalog.Revision, [], [], [], [], [], [],
            [new(AutomationDefinitionKind.Script, script.Id, script.Revision)]));
        Assert.False(File.Exists(py));
    }

    private static Guid[] Ids(string path, string file)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(path, file)));
        return document.RootElement.EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ToArray();
    }

    private static void Commit(PlanBuilderFixture fixture, AutomationChanges changes) => fixture.Definitions.Commit(
        AutomationDefinitionStore.Identity(Guid.NewGuid(), "transparent-automation", changes), changes, PlanBuilderFixture.CreatedAt);
}
