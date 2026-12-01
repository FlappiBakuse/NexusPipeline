using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Storage.Automation;
using NexusPipeline.Platform.Storage.Notifications;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class AutomationReorderTests
{
    private const string Route = "control/v1/automation/reorder";

    [Fact]
    public void AppliesTheSameEncodedSizeLimitWithoutRetainingOutput()
    {
        var exact = new string('a', StrictJson.MaximumBytes - 2);
        Assert.Equal(StrictJson.MaximumBytes, BoundedJson.Serialize(exact).Length);
        BoundedJson.RequireSize(exact);
        Assert.Throws<JsonException>(() => BoundedJson.RequireSize(exact + "a"));
    }

    [Theory]
    [InlineData("script", "scripts")]
    [InlineData("user", "users")]
    [InlineData("queue", "queues")]
    public async Task PublishesCompleteOrderAndReplaysOriginalOperation(string kind, string collection)
    {
        var members = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        await using var fixture = await ControlHttpFixture.StartAsync((_, database, _, _, _, _) =>
        {
            Seed(database, kind, members);
            return Task.CompletedTask;
        });
        var http = fixture.Client;
        var before = await http.GetFromJsonAsync<JsonElement>("control/v1/events/snapshot");
        Assert.Equal(1, before.GetProperty("state").GetProperty("catalogRevision").GetInt64());
        var first = Guid.NewGuid();
        Guid[] sorted = [members[1], members[0], members[2]];

        await Reject(http, Request(Guid.NewGuid(), 1, kind, [members[0], members[0], members[2]]), HttpStatusCode.BadRequest);
        await Reject(http, Request(Guid.NewGuid(), 1, kind, [members[0], members[2]]), HttpStatusCode.BadRequest);
        await Reject(http, Request(Guid.NewGuid(), 1, kind, [members[0], members[1], Guid.NewGuid()]), HttpStatusCode.BadRequest);
        await Reject(http, Request(Guid.NewGuid(), 1, "schedule", sorted), HttpStatusCode.BadRequest);
        await Reject(http, Request(Guid.NewGuid(), 0, kind, sorted), HttpStatusCode.Conflict, "revision_conflict");
        using var response = await http.PostAsJsonAsync(Route, Request(first, 1, kind, sorted));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var receipt = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(first, receipt.GetProperty("operationId").GetGuid());
        Assert.Equal(2, receipt.GetProperty("catalogRevision").GetInt64());
        Assert.True(receipt.GetProperty("isNew").GetBoolean());
        await AssertCatalog(http, collection, sorted, 2);

        var stream = before.GetProperty("streamId").GetGuid();
        var sequence = before.GetProperty("sequence").GetInt64();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var events = await http.GetAsync($"control/v1/events?streamId={stream:D}&afterSequence={sequence}",
            HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        events.EnsureSuccessStatusCode();
        await using var bytes = await events.Content.ReadAsStreamAsync(deadline.Token);
        using var reader = new StreamReader(bytes);
        string? line;
        do { line = await reader.ReadLineAsync(deadline.Token); }
        while (line is not null && !line.StartsWith("data: ", StringComparison.Ordinal));
        Assert.NotNull(line);
        using var change = JsonDocument.Parse(line[6..]);
        Assert.Equal(2, change.RootElement.GetProperty("data").GetProperty("catalogRevision").GetInt64());

        using var next = await http.PostAsJsonAsync(Route, Request(Guid.NewGuid(), 2, kind, members));
        next.EnsureSuccessStatusCode();
        using var replay = await http.PostAsJsonAsync(Route, Request(first, 1, kind, sorted));
        replay.EnsureSuccessStatusCode();
        var original = await replay.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(original.GetProperty("isNew").GetBoolean());
        Assert.Equal(2, original.GetProperty("catalogRevision").GetInt64());
        await Reject(http, Request(first, 1, kind, members), HttpStatusCode.Conflict, "operation_conflict");
        var operation = await http.GetFromJsonAsync<JsonElement>($"control/v1/operations/{first:D}");
        Assert.Equal("automation.reorder", operation.GetProperty("kind").GetString());
        Assert.Equal("completed", operation.GetProperty("status").GetString());
        await AssertCatalog(http, collection, members, 3);

        using var unchanged = await http.PostAsJsonAsync(Route, Request(Guid.NewGuid(), 3, kind, members));
        unchanged.EnsureSuccessStatusCode();
        await AssertCatalog(http, collection, members, 4);
    }

    [Fact]
    public void VerifiesOwnedMutationAndRollsBackOnAWriteFault()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        var service = new AutomationDefinitionService(source.Instance, new(), source.Database, source.Lease, fixture.Resources, fixture.Index);
        var before = service.Read();
        var reorder = new AutomationReorder(before.Revision, AutomationDefinitionKind.Script,
            before.Scripts.Select(value => value.Id).Reverse().ToImmutableArray());
        var operation = Guid.NewGuid();
        var operations = fixture.Count("operations");
        var sequence = source.Database.CommitSequence;
        AutomationChangeResult Apply() => service.Reorder(operation, "automation-reorder-fixture", reorder, DateTimeOffset.UtcNow, () => { });
        using (fixture.Resources.TryAcquire(Guid.NewGuid(), [new("automation:definitions", ResourceClaimMode.Reference)]).Lease)
            Assert.Equal("automation_resource_conflict", Assert.Throws<AutomationDefinitionException>(() => Apply()).Message);

        fixture.Execute("CREATE TRIGGER automation.fixture_fail_reorder BEFORE INSERT ON automation_mutations BEGIN SELECT RAISE(ABORT,'fixture'); END;");
        try
        {
            Assert.Throws<SqliteException>(() => Apply());
            Assert.Equal(before.Scripts.Select(value => (value.Id, value.Order, value.Revision)),
                service.Read().Scripts.Select(value => (value.Id, value.Order, value.Revision)));
            Assert.Equal(before.Revision, service.ReadRevision());
            Assert.Equal(operations, fixture.Count("operations"));
            Assert.Equal(sequence, source.Database.CommitSequence);
        }
        finally { fixture.Execute("DROP TRIGGER automation.fixture_fail_reorder;"); }

        fixture.Execute("UPDATE automation.automations SET arguments_json='[';");
        Assert.Throws<JsonException>(() => Apply());
        Assert.Equal(operations, fixture.Count("operations"));
        Assert.Equal(before.Revision, service.ReadRevision());
        Assert.Equal(sequence, source.Database.CommitSequence);

        fixture.Execute("UPDATE automation.automations SET arguments_json='[]';");
        Assert.True(Apply().IsNew);
        Assert.Equal(reorder.Ids.AsEnumerable(), service.Read().Scripts.Select(value => value.Id));
        Assert.Equal(operations + 1, fixture.Count("operations"));
        Assert.Equal(sequence + 1, source.Database.CommitSequence);
    }

    [Fact]
    public async Task RequiresCurrentNotificationEvidenceAndKeepsDeletedSelections()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        var definitions = new AutomationDefinitionService(source.Instance, new(), source.Database, source.Lease, fixture.Resources, fixture.Index);
        var notifications = new NotificationCatalogService(source.Instance, source.Database, source.Lease, fixture.Resources, fixture.Index, new());
        const string subject = "local:automation-notification-fixture";
        var deleted = Guid.NewGuid(); var active = Guid.NewGuid();
        var draft = new NotificationTaskInput("task", "", NotificationTaskKind.Webhook, false, NotificationChannelConfiguration.Default);
        _ = await notifications.SaveAsync(Guid.NewGuid(), subject, 0, deleted, 0, draft, []);
        _ = await notifications.SaveAsync(Guid.NewGuid(), subject, 1, active, 0, draft with { Name = "Live" }, []);
        var before = definitions.Read();
        var selected = Assert.Single(before.Queues) with { NotifyEnabled = true, NotificationTaskIds = [deleted, active] };
        var change = new AutomationChanges(before.Revision, [], [], [], [], [selected], [], []);
        _ = definitions.Change(AutomationDefinitionStore.Identity(Guid.NewGuid(), subject, change), change, DateTimeOffset.UtcNow);
        _ = await notifications.DeleteAsync(Guid.NewGuid(), subject, 2, deleted, 1);

        var revision = definitions.ReadRevision(); var operations = fixture.Count("operations"); var id = Guid.NewGuid();
        var reorder = new AutomationReorder(revision, AutomationDefinitionKind.Queue, [selected.Id]);
        AutomationChangeResult Apply() => definitions.Reorder(id, subject, reorder, DateTimeOffset.UtcNow, () => { });
        string path;
        using (var connection = DatabaseConnections.Open(source.Database.DatabasePath, readOnly: true, domains: DatabaseDomain.Notifications))
        {
            var saved = Assert.Single(NotificationCatalogRows.ReadTaskEntries(connection, null));
            Assert.Equal(active, saved.TaskId);
            path = Path.Combine(source.Instance.RuntimeRoot, saved.Definition.RelativePath);
        }
        var original = File.ReadAllBytes(path);
        var moved = path + ".fixture";
        File.Move(path, moved);
        try { Assert.ThrowsAny<IOException>(() => Apply()); }
        finally { File.Move(moved, path); }
        var corrupted = (byte[])original.Clone(); corrupted[0] ^= 0x01;
        File.WriteAllBytes(path, corrupted);
        try
        {
            Assert.ThrowsAny<IOException>(() => Apply());
            Assert.Equal(corrupted, File.ReadAllBytes(path));
        }
        finally { File.WriteAllBytes(path, original); }
        fixture.Execute("UPDATE notifications.notification_catalog_tasks SET revision=revision+1;");
        try { Assert.Equal("notification_catalog_task_rows_unbound", Assert.Throws<IOException>(() => Apply()).Message); }
        finally { fixture.Execute("UPDATE notifications.notification_catalog_tasks SET revision=revision-1;"); }
        Assert.Equal(revision, definitions.ReadRevision());
        Assert.Equal(operations, fixture.Count("operations"));

        Assert.Equal(revision + 1, Apply().CatalogRevision);
        Assert.Equal(selected.NotificationTaskIds.AsEnumerable(), Assert.Single(definitions.Read().Queues).NotificationTaskIds);
    }

    [Fact]
    public async Task RequiresEveryScriptPolicyOfTheHeldSpecializedPackage()
    {
        using var installed = new InstallRuntimeFixture(managedManifestEdit: manifest =>
            manifest["specialized"]!["instancePolicy"] = new JsonObject
            { ["selfManagedPcLaunch"] = true, ["supportsAndroid"] = false, ["requiresConfigurationSync"] = true });
        try
        {
            _ = await installed.Session().ApplyAsync(installed.Prepared, default);
            installed.Prepared.Dispose(); installed.Verified.Dispose(); installed.Root.Dispose();
            var catalog = installed.Package.Catalog;
            var definitions = new AutomationDefinitionService(catalog.Instance, catalog.Contracts, catalog.Database, catalog.Lease,
                catalog.Resources, catalog.Index, installed.Roots);
            var store = new AutomationDefinitionStore(catalog.Database);
            const string subject = "local:automation-specialized-fixture";
            var seed = AutomationDefinitionSeed.Create(Path.Combine(Path.GetDirectoryName(catalog.Instance.RuntimeRoot)!, "sort-source"));
            var first = seed.Scripts[0] with { Kind = AutomationKind.Specialized, ExtensionId = "fixture-plugin", UpdateConfigurationAtFinish = true };
            var second = first with { Id = Guid.NewGuid(), Name = "Second", Order = 1,
                Target = new(AutomationTargetKind.Pc, true, 0, false,
                    new(first.Executable, [], first.Executable, AutomationPcReadiness.VisibleWindow), null) };
            var change = seed with { Scripts = [first, second] };
            _ = store.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), subject, change), change, DateTimeOffset.UtcNow);
            var revision = store.ReadRevision();
            var reorder = new AutomationReorder(revision, AutomationDefinitionKind.Script, [second.Id, first.Id]);
            var operation = Guid.NewGuid();
            using (catalog.Resources.TryAcquire(Guid.NewGuid(), [new("extension:fixture-plugin", ResourceClaimMode.Mutation)]).Lease)
                Assert.Equal("automation_resource_conflict", Assert.Throws<AutomationDefinitionException>(() => Apply()).Message);
            Assert.Equal("automation_specialized_policy_conflict", Assert.Throws<AutomationDefinitionException>(() => Apply()).Message);
            Assert.Equal(revision, definitions.ReadRevision());

            var good = store.Read().Scripts.Single(item => item.Id == second.Id) with { Target = null };
            change = new(revision, [], [good], [], [], [], [], []);
            _ = store.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), subject, change), change, DateTimeOffset.UtcNow);
            reorder = reorder with { ExpectedCatalogRevision = revision + 1 };
            var extra = Path.Combine(installed.Target, "fixture-unlisted.txt");
            File.WriteAllText(extra, "unexpected member");
            try { Assert.Equal("file_tree_lease_namespace_changed", Assert.Throws<IOException>(() => Apply()).Message); }
            finally { File.Delete(extra); }
            Assert.Equal(revision + 2, Apply().CatalogRevision);
            Assert.Equal(reorder.Ids.AsEnumerable(), store.Read().Scripts.Select(value => value.Id));

            AutomationChangeResult Apply() => definitions.Reorder(operation, subject, reorder, DateTimeOffset.UtcNow, () => { });
        }
        finally { await installed.Activator.StopAllAsync(TimeSpan.FromSeconds(10)); }
    }

    private static void Seed(StateDatabase database, string kind, Guid[] ids)
    {
        var root = new AutomationRoot(Guid.NewGuid(), 0, "Fixture", AutomationRootKind.External,
            Path.Combine(Path.GetDirectoryName(database.RuntimeRoot)!, "fixture-files"));
        var first = new AutomationScript(Guid.NewGuid(), 0, "Fixture", AutomationKind.Generic, root.Id, null,
            new(root.Id, "fixture.exe"), [], [], [], new(1, 0, 0), new(AutomationJudgementLanguage.Keywords, [], [], null));
        var scripts = kind == "script" ? ids.Select((id, i) => first with { Id = id, Order = i }).ToImmutableArray() : [first];
        var users = kind == "user" ? ids.Select((id, i) => new AutomationUser(id, 0, "Fixture", i)).ToImmutableArray() : [];
        var queues = kind == "queue" ? ids.Select((id, i) => new AutomationQueue(id, 0, "Fixture", [first.Id],
            AutomationCompletionAction.None) { Order = i }).ToImmutableArray() : [];
        var changes = new AutomationChanges(0, [root], scripts, users, [], queues, [], []);
        new AutomationDefinitionStore(database).Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "fixture", changes),
            changes, DateTimeOffset.UtcNow);
    }

    private static object Request(Guid operationId, long expectedCatalogRevision, string kind, Guid[] ids) =>
        new { format = "nexus.control.automation-reorder", version = 1, operationId, expectedCatalogRevision, kind, ids };

    private static async Task Reject(HttpClient http, object request, HttpStatusCode status, string? code = null)
    {
        using var response = await http.PostAsJsonAsync(Route, request);
        Assert.Equal(status, response.StatusCode);
        if (code is not null) Assert.Equal(code, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    private static async Task AssertCatalog(HttpClient http, string collection, Guid[] ids, long revision)
    {
        var catalog = await http.GetFromJsonAsync<JsonElement>("control/v1/automation");
        Assert.Equal(revision, catalog.GetProperty("catalogRevision").GetInt64());
        Assert.Equal(ids.Select((id, index) => (id, index)), catalog.GetProperty("bundle").GetProperty(collection).EnumerateArray()
            .Select(value => (value.GetProperty("id").GetGuid(), value.GetProperty("order").GetInt32())));
        var revisions = catalog.GetProperty("revisions").EnumerateArray().ToDictionary(value => value.GetProperty("id").GetGuid(),
            value => value.GetProperty("revision").GetInt64());
        Assert.All(ids, id => Assert.Equal(revision, revisions[id]));
        Assert.All(revisions.Where(value => !ids.Contains(value.Key)), value => Assert.Equal(1, value.Value));
    }
}
