using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Control;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Host.Control.Automation;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class AccountDefinitionChangeTests
{
    [Fact]
    public void RequiresCurrentDefinitionsAndCommitsTheRenameAtomically()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        var cases = UseCases(fixture);
        var catalog = source.Definitions.Read();
        var account = catalog.Users.Single(item => item.Id == source.UserA);
        var edits = Rename(catalog, account);
        var operations = fixture.Count("operations");
        var command = new AutomationControlChange(Guid.NewGuid(), edits);
        Assert.Throws<UnauthorizedAccessException>(() => cases.Change(Caller(ControlOrigin.Mcp), command, null, null));
        Assert.Throws<AutomationConflictException>(() => cases.Change(Caller(), command with
            { Changes = edits with { ExpectedCatalogRevision = catalog.Revision - 1 } }, null, null));
        Assert.Throws<AutomationConflictException>(() => cases.Change(Caller(), command with
            { Changes = edits with { Users = [edits.Users[0] with { Revision = 0 }] } }, null, null));

        var invalidSelection = edits.Users[0] with { BindingOverrides = account.BindingOverrides with
            { Notification = account.BindingOverrides.Notification with { NotificationTaskIds = [Guid.Empty] } } };
        Assert.Throws<NotificationTaskException>(() => cases.Change(Caller(), command with { Changes = edits with { Users = [invalidSelection] } }, null, null));

        var scripts = Path.Combine(new RuntimeLayout(source.Instance).Config, "scripts.json");
        var original = File.ReadAllBytes(scripts);
        File.WriteAllText(scripts, "[");
        try { Assert.Throws<IOException>(() => cases.Change(Caller(), command, null, null)); }
        finally { File.WriteAllBytes(scripts, original); }
        fixture.Execute("CREATE TRIGGER main.fixture_rename_failure BEFORE INSERT ON automation_mutations BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        try { Assert.Throws<SqliteException>(() => cases.Change(Caller(), command, null, null)); }
        finally { fixture.Execute("DROP TRIGGER main.fixture_rename_failure;"); }
        Assert.Equal(operations, fixture.Count("operations"));
        Assert.Equal(catalog.Revision, source.Definitions.ReadRevision());
        Assert.Equal(account.Name, source.Definitions.Read().Users.Single(item => item.Id == account.Id).Name);

        var reply = JsonSerializer.SerializeToElement(cases.Change(Caller(), command, null, null), JsonSerializerOptions.Web);
        var saved = source.Definitions.Read();
        Assert.True(reply.GetProperty("isNew").GetBoolean());
        Assert.Equal(catalog.Revision + 1, saved.Revision);
        Assert.Equal(("Renamed account", account.Revision + 1), saved.Users.Where(item => item.Id == account.Id)
            .Select(item => (item.Name, item.Revision)).Single());
        Assert.Equal(catalog.Bindings.Select(item => (item.Id, item.Revision)), saved.Bindings.Select(item => (item.Id, item.Revision)));
        Assert.False(JsonSerializer.SerializeToElement(cases.Change(Caller(), command, null, null), JsonSerializerOptions.Web).GetProperty("isNew").GetBoolean());
        Assert.Equal(operations + 1, fixture.Count("operations"));
    }

    [Fact]
    public void PublishesBindingSourcesWithTheirDefinitions()
    {
        using var fixture = new ExecutionAdmissionFixture(otherExtensionId: "fixture-extension");
        var source = fixture.Source;
        var cases = UseCases(fixture);
        var catalog = source.Definitions.Read();
        var binding = catalog.Bindings.Single(item => item.Id == source.OtherBinding);
        var script = catalog.Scripts.Single(item => item.Id == binding.ScriptId);
        var access = new ConfigurationDocumentAccess([new(new([]), true)], [new(new([]), true)], []);
        script = script with { ConfigurationPaths = [new(script.RootId, "fixture.json")],
            AdapterResources = [new("fixture", 0, "", 1, ConfigurationSyntax.Json, access)] };
        var declaration = new AutomationChanges(catalog.Revision, [], [script], [], [], [], [], []);
        _ = source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "fixture", declaration), declaration, DateTimeOffset.UtcNow);
        catalog = source.Definitions.Read();
        script = catalog.Scripts.Single(item => item.Id == binding.ScriptId);
        var selected = new BindingScriptSource("account-test", script.RootId, script.Executable,
            script.Arguments, script.ConfigurationPaths, script.LogPaths);
        var change = BindingConfigurationSource.Change(source.Instance, new(), binding, script, selected, null, 0L);
        var revisions = new ConfigurationRevisionStore(source.Instance, source.Database, new());
        _ = revisions.Commit(ConfigurationRevisionStore.Identity(Guid.NewGuid(), "fixture", change), change, DateTimeOffset.UtcNow);
        var current = source.Definitions.Read();
        Assert.Equal(catalog.Revision + 1, current.Revision);
        Assert.Equal("account-test", current.Bindings.Single(item => item.Id == binding.Id).Source?.CandidateId);
        var file = Path.Combine(new RuntimeLayout(source.Instance).Config, "bindings.json");
        var bytes = File.ReadAllBytes(file);
        using (var document = JsonDocument.Parse(bytes))
            Assert.Equal("account-test", document.RootElement.EnumerateArray().Single(item => item.GetProperty("id").GetGuid() == binding.Id)
                .GetProperty("source").GetProperty("candidateId").GetString());

        var entry = Assert.Single(change.Tree.Entries);
        var receipt = Path.Combine(source.Instance.RuntimeRoot, "blobs", "content", entry.Sha256 + ".bin");
        var content = File.ReadAllBytes(receipt);
        File.WriteAllText(receipt, "damaged historical bytes");
        try
        {
            var command = new AutomationControlChange(Guid.NewGuid(), Rename(current, current.Users.Single(item => item.Id == binding.UserId)));
            _ = cases.Change(Caller(), command, null, null);
            Assert.Equal("account-test", source.Definitions.Read().Bindings.Single(item => item.Id == binding.Id).Source?.CandidateId);
        }
        finally { File.WriteAllBytes(receipt, content); }
    }

    private static AutomationUseCases UseCases(ExecutionAdmissionFixture fixture)
    {
        var source = fixture.Source;
        return new(new AutomationDefinitionService(source.Instance, new(), source.Database, source.Lease,
            fixture.Resources, fixture.Index, null), new(new()));
    }

    private static AuthenticatedControlRequest Caller(ControlOrigin origin = ControlOrigin.Remote) =>
        new(origin, "account-change-fixture", null, () => new(true, true));

    private static AutomationChanges Rename(AutomationCatalog catalog, AutomationUser account) =>
        new(catalog.Revision, [], [], [account with { Name = "Renamed account" }], [], [], [], []);
}
