using System.Net;
using System.Text.Json;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
#if NEXUS_FAST_BUILD
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
#endif

namespace NexusPipeline.StorageTests;

public sealed partial class DebugModeTests
{
    private const string AdapterEditor = "/control/v1/configuration/editor";
    private const string AdapterRoute = "/control/v1/adapters/";

#if NEXUS_FAST_BUILD
    [Fact]
    public async Task DiscoversAndRepairsFromTheFastPayloadWithoutAnInstallationRow()
    {
        const string extension = "bettergi";
        const string subject = "fast-debug-adapter";
        var instance = NewInstance();
        var coordinator = Enable(instance);
        _ = coordinator.Request(Start(instance, coordinator), DebugProfile.Light, 600, DebugSeedMode.Fixed, Guid.NewGuid());
        using var lease = InstanceLease.Acquire(instance, new());
        lease.BindDebugSession(coordinator.PrepareBeforeStartup(lease, installing: false));
        var database = RuntimeStorage.Initialize(instance, lease);
        var contracts = new ContractReader();
        var roots = new PayloadApplyRoots(AppContext.BaseDirectory, Path.Combine(instance.RuntimeRoot, "extensions"));
        var recovery = RuntimeOperationRecovery.Recover(instance, contracts, database, lease, roots);
        var resources = new ResourceLeaseManager(new(recovery, TimeProvider.System));
        await using var runtime = new ExtensionRuntimeLifecycle(instance, database, lease, contracts, roots, resources, recovery, new(), null);
        var secrets = new SecretAccessPolicy(instance, database, lease, resources);
        runtime.ConfigurePorts(new(null, null, secrets, null, null, null, null));
        var adapters = runtime.CreateAdapterService(secrets);
        Assert.DoesNotContain(extension, ExtensionInstalledRows.ReadIds(database, installedOnly: false));
        var details = new ExtensionDetailsReader(instance, database, lease, contracts, roots).Read(extension);
        Assert.NotNull(details);

        var definitions = new AutomationDefinitionStore(database);
        var catalog = definitions.Read();
        var sample = catalog.Scripts.Single(item => item.Order == 0);
        var sampleBinding = catalog.Bindings.Single(item => item.ScriptId == sample.Id);
        var added = sample with { Id = Guid.NewGuid(), Revision = 0, Order = catalog.Scripts.Length, Name = "Fast repair", ExtensionId = extension };
        var addedBinding = new AutomationBinding(Guid.NewGuid(), 0, sampleBinding.UserId, added.Id, true, 0);
        var change = new AutomationChanges(catalog.Revision, [], [added], [], [addedBinding], [], [], []);
        var now = DateTimeOffset.UtcNow;
        definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), subject, change), change, now);
        catalog = definitions.Read();
        var script = catalog.Scripts.Single(item => item.Id == added.Id);
        var binding = catalog.Bindings.Single(item => item.Id == addedBinding.Id);
        var resource = Assert.Single(script.AdapterResources);
        var address = new ConfigurationAddress(binding.Id, resource.ResourceId);
        var revisions = new ProfileSnapshotService.Revisions(instance, database, contracts);
        var original = revisions.Read(new(sampleBinding.Id, resource.ResourceId))!;
        var save = new ConfigurationRevisionChange(address, 0, binding.Revision,
            AdapterConfigurationPolicy.Contract(script, resource), original.Tree, ConfigurationUpdateKind.Manual);
        var saved = revisions.Commit(ProfileSnapshotService.Revisions.Identity(Guid.NewGuid(), subject, save), save, now);
        var request = new AdapterSelection(Guid.NewGuid(), binding.Id, binding.Revision, extension, details.InstalledRevision,
            [new(resource.ResourceId, saved.Saved.Revision, resource.RelativePath)], []);
        var discovery = await adapters.DiscoverAsync(subject, request, default, null);
        Assert.NotEmpty(discovery.Tasks);
        Assert.Equal(details.InstalledRevision, discovery.Source.InstalledRevision);
        Assert.Equal(new ExtensionInstallations(database, contracts, roots).ReadRuntime(extension)!.Metadata.Package.ManifestSha256,
            discovery.Source.ManifestSha256);

        var stamp = Assert.Single(discovery.Source.Resources);
        var repair = request with { ConfigurationIntents = [
            new(new(request.OperationId, resource.ResourceId, saved.Saved.Revision, stamp.Sha256),
                [new(DebugAdapterConfiguration.Selector, JsonSerializer.SerializeToElement(false), JsonSerializer.SerializeToElement(true), true)])
        ] };
        var proposal = await adapters.ProposeConfigurationAsync(subject, repair, default, null);
        Assert.Single(proposal.Patches);
        var preview = await adapters.PreviewRepairAsync(subject, repair, 0, proposal.ProposalDigest, default, null);
        Assert.True(preview.HasChanges);
        var applied = await adapters.ApplyRepairAsync(subject, repair, 0, proposal.ProposalDigest, now, default, null);
        Assert.Equal(saved.Saved.Revision + 1, applied.Saved.Revision);
        Assert.True(DebugAdapterConfiguration.ReadFlag(revisions, revisions.Read(address)!, resource.RelativePath));
    }
#endif

    [Fact]
    public async Task SimulatedDraftDiscoveryAndRepairPublishTasksOnlyOnApply()
    {
        var instance = NewInstance();
        _ = Enable(instance);
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = ExecutionClient(address);
            await Switch(client, instance, await ExecutionHostPid(client), "light");
            using var fixture = await Json(client, "/control/v1/automation");
            var bundle = fixture.RootElement.GetProperty("bundle");
            var script = bundle.GetProperty("scripts")[0];
            var scriptId = script.GetProperty("id").GetGuid();
            var scriptRevision = Assert.Single(fixture.RootElement.GetProperty("revisions").EnumerateArray(),
                item => item.GetProperty("id").GetGuid() == scriptId).GetProperty("revision").GetInt64();
            var userId = bundle.GetProperty("users")[0].GetProperty("id").GetGuid();
            var bindingId = Guid.NewGuid();
            var sessionId = Guid.NewGuid();
            using (var draft = await OpenSimulationEditor(client, sessionId, bindingId, 0, scriptRevision, new { userId, scriptId }))
                Assert.False(draft.RootElement.GetProperty("session").GetProperty("simulationExtraTask").GetBoolean());
            var candidateId = Guid.NewGuid();
            using (var staged = await SaveSimulationEditor(client, sessionId, candidateId, false))
                Assert.Equal(candidateId, staged.RootElement.GetProperty("draftCandidate").GetGuid());

            var operationId = Guid.NewGuid();
            var draftRequest = new { bindingId, userId, scriptId, scriptRevision, candidateId, operationId };
            using (var discovered = await PostPlugin(client, AdapterRoute + "discover-draft", draftRequest))
            {
                Assert.Equal(candidateId, discovered.RootElement.GetProperty("candidateId").GetGuid());
                Assert.Equal(bindingId, discovered.RootElement.GetProperty("bindingId").GetGuid());
                Assert.Equal(userId, discovered.RootElement.GetProperty("userId").GetGuid());
                Assert.Equal(scriptId, discovered.RootElement.GetProperty("scriptId").GetGuid());
                Assert.False(HasExtraTask(discovered.RootElement));
            }
            await AssertPluginError(client, AdapterRoute + "discover-draft", draftRequest with { userId = Guid.NewGuid() },
                HttpStatusCode.Conflict, "configuration_draft_missing");
            await AssertMissing(client, $"{Operations}/{operationId}");
            using (var before = await Json(client, "/control/v1/automation"))
                Assert.DoesNotContain(before.RootElement.GetProperty("bundle").GetProperty("bindings").EnumerateArray(),
                    item => item.GetProperty("id").GetGuid() == bindingId);
            using (await PostPlugin(client, "/control/v1/automation/change-drafts", new
            {
                candidates = new[] { candidateId },
                change = new
                {
                    format = "nexus.control.automation-change", version = 1, operationId = Guid.NewGuid(),
                    expectedCatalogRevision = fixture.RootElement.GetProperty("catalogRevision").GetInt64(),
                    roots = Array.Empty<object>(), scripts = Array.Empty<object>(), users = Array.Empty<object>(),
                    queues = Array.Empty<object>(), schedules = Array.Empty<object>(), removed = Array.Empty<object>(),
                    bindings = new[] { new { expectedRevision = 0, value = new { id = bindingId, userId, scriptId, enabled = true,
                        priority = 0, notifyEnabled = false, notificationTaskIds = Array.Empty<Guid>() } } }
                }
            })) { }

            var request = AdapterSelection(bindingId, operationId, 1);
            using var initial = await PostAdapter(client, "discover", request);
            Assert.False(HasExtraTask(initial.RootElement));
            using var proposed = await PostAdapter(client, "propose", request);
            var digest = proposed.RootElement.GetProperty("proposalDigest").GetString()!;
            Assert.Single(proposed.RootElement.GetProperty("candidates").EnumerateArray());
            using (var preview = await PostAdapter(client, "previewRepair", request, digest, 0))
                Assert.True(preview.RootElement.GetProperty("hasChanges").GetBoolean());
            await AssertMissing(client, $"{Operations}/{operationId}");
            using (var unchanged = await PostAdapter(client, "discover", request))
                Assert.Equal(initial.RootElement.GetProperty("source").GetRawText(), unchanged.RootElement.GetProperty("source").GetRawText());

            await AssertPluginError(client, AdapterRoute + "applyRepair", AdapterCommand("applyRepair", request, new string('0', 64), 0),
                HttpStatusCode.Conflict, "resource_unavailable");
            await AssertPluginError(client, AdapterRoute + "applyRepair", AdapterCommand("applyRepair", request, digest, 1),
                HttpStatusCode.Conflict, "resource_unavailable");
            using (var applied = await PostAdapter(client, "applyRepair", request, digest, 0))
                Assert.Equal(2, applied.RootElement.GetProperty("revision").GetInt64());
            using (var replay = await PostAdapter(client, "applyRepair", request, digest, 0))
                Assert.False(replay.RootElement.GetProperty("isNew").GetBoolean());
            using (var updated = await PostAdapter(client, "discover", AdapterSelection(bindingId, Guid.NewGuid(), 2)))
                Assert.True(HasExtraTask(updated.RootElement));

            var selection = Selection(await ExecutionFixture(client), new { kind = "binding", bindingId });
            using (var plan = await PostPlugin(client, Execution + "/preview", selection))
            {
                Assert.True(plan.RootElement.GetProperty("hasRunnable").GetBoolean());
                Assert.True(HasExtraTask(Assert.Single(plan.RootElement.GetProperty("items").EnumerateArray())));
            }
            using (await PostPlugin(client, "/control/v1/debug/running", new { executionSpeed = "realistic", executionOutcome = "succeed" })) { }
            var (start, run, attempt) = await StartExecution(client, selection);
            using (var active = await Json(client, Execution + "/active"))
                Assert.True(HasExtraTask(Assert.Single(Assert.Single(active.RootElement.GetProperty("items").EnumerateArray())
                    .GetProperty("steps").EnumerateArray())));
            await CancelExecution(client, start, run, attempt, "execution.cancel");
            using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
            Assert.Equal(56L, DatabaseConnections.Scalar(connection, "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name NOT LIKE 'sqlite_%';"));
        });
    }

    [Fact]
    public async Task SimulatedNativeEditorCancelPreservesTheOriginalAndSaveUpdatesTheTask()
    {
        var instance = NewInstance();
        _ = Enable(instance);
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = ExecutionClient(address);
            await Switch(client, instance, await ExecutionHostPid(client), "light");
            var binding = (await ExecutionFixture(client)).Binding;
            using var original = await PostAdapter(client, "discover", AdapterSelection(binding, Guid.NewGuid(), 1));
            var session = Guid.NewGuid();
            using (var open = await OpenSimulationEditor(client, session, binding, 1, 1))
            {
                var editing = open.RootElement.GetProperty("session");
                Assert.Equal("editing", editing.GetProperty("phase").GetString(), ignoreCase: true);
                Assert.False(editing.GetProperty("simulationExtraTask").GetBoolean());
            }
            using (await PostPlugin(client, $"{AdapterEditor}/{session}/cancel", new
            {
                format = "nexus.control.native-editor-finish", version = 1, expectedSessionRevision = 2, operationId = Guid.NewGuid()
            })) { }
            using (var unchanged = await PostAdapter(client, "discover", AdapterSelection(binding, Guid.NewGuid(), 1)))
                Assert.Equal(original.RootElement.GetProperty("source").GetRawText(), unchanged.RootElement.GetProperty("source").GetRawText());

            session = Guid.NewGuid();
            using (await OpenSimulationEditor(client, session, binding, 1, 1)) { }
            var saveId = Guid.NewGuid();
            using (var save = await SaveSimulationEditor(client, session, saveId, true))
                Assert.Equal("saved", save.RootElement.GetProperty("session").GetProperty("phase").GetString(), ignoreCase: true);
            using (await SaveSimulationEditor(client, session, saveId, true)) { }
            using var saved = await PostAdapter(client, "discover", AdapterSelection(binding, Guid.NewGuid(), 2));
            Assert.True(HasExtraTask(saved.RootElement));
        });
    }

    private static bool HasExtraTask(JsonElement result) => Assert.Single(result.GetProperty("tasks").EnumerateArray(),
        item => item.GetProperty("taskId").GetString() == "task-6").GetProperty("isSelected").GetBoolean();

    private static object AdapterSelection(Guid bindingId, Guid operationId, long resourceRevision) => new
    {
        bindingId, operationId, expectedBindingRevision = 1, extensionId = "debug-plugin-current", expectedInstalledRevision = 1,
        resources = new[] { new { resourceId = "project", expectedRevision = resourceRevision, relativePath = "sample.json" } }
    };

    private static object AdapterCommand(string action, object selection, string? proposalDigest, int? candidateIndex) => new
    { format = "nexus.control.adapter-command", version = 1, action, selection, proposalDigest, candidateIndex };

    private static Task<JsonDocument> PostAdapter(HttpClient client, string action, object selection, string? digest = null, int? index = null) =>
        PostPlugin(client, AdapterRoute + action, AdapterCommand(action, selection, digest, index));

    private static Task<JsonDocument> OpenSimulationEditor(HttpClient client, Guid sessionId, Guid bindingId,
        long expectedBindingRevision, long expectedScriptRevision, object? draft = null) => PostPlugin(client, AdapterEditor + "/open-binding",
        draft is null ? new { sessionId, bindingId, expectedBindingRevision, expectedScriptRevision } :
            (object)new { sessionId, bindingId, expectedBindingRevision, expectedScriptRevision, draft });

    private static Task<JsonDocument> SaveSimulationEditor(HttpClient client, Guid sessionId, Guid operationId, bool simulationExtraTask) =>
        PostPlugin(client, $"{AdapterEditor}/{sessionId}/save-binding", new { operationId, expectedSessionRevision = 2, simulationExtraTask });
}
