using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Automation;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

public sealed class AutomationImportTests
{
    [Fact(DisplayName = "Definitions Export Into Another New Instance Using Only Its Explicitly Selected Roots")]
    public void RemapsExplicitRoots()
    {
        var source = Create(populate: true);
        var target = Create(populate: false);
        var catalog = source.Store.Read();
        var bytes = new AutomationBundleCodec(new()).Encode(catalog, DateTimeOffset.UtcNow, default, null);
        var roots = SelectedRoots(catalog, target.Root, "selected");
        var before = Fingerprints(target.Instance.RuntimeRoot);
        var previewer = new AutomationImportPreviewer(target.Instance, new(), target.Database);
        var operation = Guid.NewGuid();
        var preview = previewer.Preview(operation, bytes, roots, 0);
        Assert.True(preview.CanApply);
        Assert.Equal(before, Fingerprints(target.Instance.RuntimeRoot));
        var same = previewer.Preview(operation, bytes, roots, 0);
        AutomationImportPreviewer.RequireSamePreview(same, preview.InputDigest, preview.PreviewDigest);
        Assert.Empty(same.Bundle.Attachments);
        var result = target.Store.Commit(AutomationDefinitionStore.Identity(operation, "fixture", same.Bundle.Definitions), same.Bundle.Definitions, DateTimeOffset.UtcNow);
        Assert.True(result.IsNew);
        Assert.NotEqual(before, Fingerprints(target.Instance.RuntimeRoot));
        var imported = target.Store.Read();
        Assert.Equal(catalog.Scripts.Single().Id, imported.Scripts.Single().Id);
        Assert.Equal(roots.Single().Value, imported.Roots.Single().Path);
        Assert.Equal(catalog.Queues.Single().ScriptIds.ToArray(), imported.Queues.Single().ScriptIds.ToArray());
        Assert.Equal(2, imported.Users.Length);
        Assert.All(imported.Bindings, value => Assert.False(value.IsEnabled));
    }

    [Theory(DisplayName = "Template Paths Cannot Escape The Selected Root Or Use Windows Device And Stream Aliases")]
    [InlineData("../outside.exe", true)]
    [InlineData("run.exe:stream", true)]
    [InlineData("CON", false)]
    [InlineData("run.exe.", false)]
    public void RejectsEscapingPaths(string path, bool schemaFailure)
    {
        var source = Create(populate: true);
        var target = Create(populate: false);
        var catalog = source.Store.Read();
        var document = JsonNode.Parse(new AutomationBundleCodec(new()).Encode(catalog, DateTimeOffset.UtcNow, catalog.Scripts.Single().Id, null))!;
        document["scripts"]![0]!["executable"]!["relative"] = path;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document);
        var roots = SelectedRoots(catalog, target.Root, "selected");
        var previewer = new AutomationImportPreviewer(target.Instance, new(), target.Database);
        var before = Fingerprints(target.Instance.RuntimeRoot);
        if (schemaFailure) Assert.Throws<JsonException>(() => previewer.Preview(Guid.NewGuid(), bytes, roots, 0));
        else Assert.Throws<IOException>(() => previewer.Preview(Guid.NewGuid(), bytes, roots, 0));
        Assert.Equal(before, Fingerprints(target.Instance.RuntimeRoot));
    }

    private static IReadOnlyDictionary<Guid, string> SelectedRoots(AutomationCatalog source, string root, string name) =>
        source.Roots.ToDictionary(value => value.Id, value =>
        {
            var selected = Path.Combine(root, name, value.Id.ToString("N"));
            Directory.CreateDirectory(selected);
            File.WriteAllBytes(Path.Combine(selected, "run.exe"), [1, 2, 3]);
            return selected;
        });

    private static Fixture Create(bool populate)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "automation-import-" + Guid.NewGuid().ToString("N"));
        var instance = new InstanceRoot(new()).OpenOrCreate(Path.Combine(root, "runtime"));
        var database = NexusStateDatabase.CreateFresh(instance, null);
        var store = new AutomationDefinitionStore(database);
        if (populate)
        {
            var initial = AutomationDefinitionSeed.Create(root);
            store.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "fixture", initial), initial, DateTimeOffset.UtcNow);
        }
        return new(root, instance, database, store);
    }

    private static string[] Fingerprints(string root) => RuntimeFingerprint.Capture(root);
    private sealed record Fixture(string Root, RuntimeInstance Instance, NexusStateDatabase Database, AutomationDefinitionStore Store);
}
