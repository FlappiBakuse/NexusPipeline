using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Control;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Host.Control.Automation;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Storage.Automation;
using NexusPipeline.Platform.Storage.Configuration;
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
        Assert.Throws<UnauthorizedAccessException>(() => cases.Change(Caller(ControlOrigin.Mcp), command));
        Assert.Throws<AutomationConflictException>(() => cases.Change(Caller(), command with
            { Changes = edits with { ExpectedCatalogRevision = catalog.Revision - 1 } }));
        Assert.Throws<AutomationConflictException>(() => cases.Change(Caller(), command with
            { Changes = edits with { Users = [edits.Users[0] with { Revision = 0 }] } }));

        var invalidSelection = edits.Users[0] with { BindingOverrides = account.BindingOverrides with
            { Notification = account.BindingOverrides.Notification with { NotificationTaskIds = [Guid.Empty] } } };
        Assert.Throws<NotificationTaskException>(() => cases.Change(Caller(), command with { Changes = edits with { Users = [invalidSelection] } }));

        var script = catalog.Scripts[0];
        fixture.Execute($"UPDATE automation.automations SET arguments_json='[' WHERE automation_id='{script.Id:D}';");
        try { Assert.Throws<JsonException>(() => cases.Change(Caller(), command)); }
        finally
        {
            var arguments = JsonSerializer.Serialize(script.Arguments).Replace("'", "''", StringComparison.Ordinal);
            fixture.Execute($"UPDATE automation.automations SET arguments_json='{arguments}' WHERE automation_id='{script.Id:D}';");
        }
        fixture.Execute("CREATE TRIGGER automation.fixture_rename_failure BEFORE INSERT ON automation_mutations BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        try { Assert.Throws<SqliteException>(() => cases.Change(Caller(), command)); }
        finally { fixture.Execute("DROP TRIGGER automation.fixture_rename_failure;"); }
        Assert.Equal(operations, fixture.Count("operations"));
        Assert.Equal(catalog.Revision, source.Definitions.ReadRevision());
        Assert.Equal(account.Name, source.Definitions.Read().Users.Single(item => item.Id == account.Id).Name);

        var reply = JsonSerializer.SerializeToElement(cases.Change(Caller(), command), JsonSerializerOptions.Web);
        var saved = source.Definitions.Read();
        Assert.True(reply.GetProperty("isNew").GetBoolean());
        Assert.Equal(catalog.Revision + 1, saved.Revision);
        Assert.Equal(("Renamed account", account.Revision + 1), saved.Users.Where(item => item.Id == account.Id)
            .Select(item => (item.Name, item.Revision)).Single());
        Assert.Equal(catalog.Bindings.Select(item => (item.Id, item.Revision)), saved.Bindings.Select(item => (item.Id, item.Revision)));
        Assert.False(JsonSerializer.SerializeToElement(cases.Change(Caller(), command), JsonSerializerOptions.Web).GetProperty("isNew").GetBoolean());
        Assert.Equal(operations + 1, fixture.Count("operations"));
    }

    [Fact]
    public void ProtectsExistingAndNewlyPublishedBindingSources()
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
        var change = BindingConfigurationSource.Change(source.Instance, new(), binding, script, selected, null);
        var revisions = new ConfigurationRevisionStore(source.Instance, source.Database, new());
        _ = revisions.Commit(ConfigurationRevisionStore.Identity(Guid.NewGuid(), "fixture", change), change, DateTimeOffset.UtcNow);
        var entry = Assert.Single(change.Tree.Entries);
        var file = Path.Combine(source.Instance.RuntimeRoot, "blobs", "content", entry.Sha256 + ".bin");
        var bytes = File.ReadAllBytes(file);
        var invalid = (byte[])bytes.Clone(); invalid[0] ^= 1;
        var operations = fixture.Count("operations");
        var command = new AutomationControlChange(Guid.NewGuid(), Rename(catalog, catalog.Users.Single(item => item.Id == binding.UserId)));
        File.WriteAllBytes(file, invalid);
        try
        {
            Assert.Equal("immutable_blob_mismatch", Assert.Throws<IOException>(() => cases.Change(Caller(), command)).Message);
            fixture.Execute($"DELETE FROM configuration.configuration_current WHERE binding_id='{binding.Id:D}' AND resource_id='$script-source';");
            using var writes = new DatabaseWriteScope(source.Database.DatabasePath);
            var connection = DatabaseWriteScope.Borrow(source.Database.DatabasePath)!;
            using var trigger = connection.CreateCommand();
            trigger.CommandText = $"""
                CREATE TEMP TRIGGER fixture_new_source AFTER INSERT ON main.operations WHEN NEW.operation_id='{command.OperationId:D}'
                BEGIN INSERT INTO configuration_current VALUES('{binding.Id:D}','$script-source',1); END;
                """;
            trigger.ExecuteNonQuery();
            Assert.Equal("immutable_blob_mismatch", Assert.Throws<IOException>(() => cases.Change(Caller(), command)).Message);
            Assert.Equal(catalog.Revision, source.Definitions.ReadRevision());
            Assert.Equal(operations, fixture.Count("operations"));
            Assert.Equal(invalid, File.ReadAllBytes(file));

            File.WriteAllBytes(file, bytes);
            _ = cases.Change(Caller(), command);
            var saved = source.Definitions.Read();
            Assert.Equal("account-test", saved.Bindings.Single(item => item.Id == binding.Id).Source?.CandidateId);
            Assert.Equal(catalog.Revision + 1, saved.Revision);
        }
        finally { File.WriteAllBytes(file, bytes); }
    }

    private static AutomationUseCases UseCases(ExecutionAdmissionFixture fixture)
    {
        var source = fixture.Source;
        return new(new AutomationDefinitionService(source.Instance, new(), source.Database, source.Lease,
            fixture.Resources, fixture.Index), new(new()));
    }

    private static AuthenticatedControlRequest Caller(ControlOrigin origin = ControlOrigin.Remote) =>
        new(origin, "account-change-fixture", null, () => new(true, true));

    private static AutomationChanges Rename(AutomationCatalog catalog, AutomationUser account) =>
        new(catalog.Revision, [], [], [account with { Name = "Renamed account" }], [], [], [], []);
}
