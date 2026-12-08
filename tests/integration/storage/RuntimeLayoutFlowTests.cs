using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Records;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class RuntimeLayoutFlowTests
{
    [Fact]
    public async Task PublishesRunMediaAndNotifies()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        var fixture = new AndroidRuntimeFixture(configuration: true, hooks: true, launch: false, forceClose: false,
            capture: true, captureMode: "rgba", accept: false, importConfiguration: true);
        await fixture.ExecuteAsync(async () =>
        {
            var task = Guid.NewGuid();
            await SaveTask(fixture, sink.Address, task);
            Import(fixture);
            await Run(fixture, sink, task, AutomationJudgementLanguage.JavaScript,
                "function nexusJudge(value) { return {outcome:value.isFinal?'succeeded':'unverified',reason:'fixture_js'}; }");
        });
    }

    [Fact]
    public async Task RunsAndPublishesInOneInstance()
    {
        await using var sink = new NotificationHttpSink((_, _) => Task.FromResult(new NotificationSinkReply(200, "")));
        var fixture = new AndroidRuntimeFixture(configuration: true, hooks: true, launch: false, forceClose: false,
            capture: true, captureMode: "rgba", accept: false, importConfiguration: true);
        var instance = fixture.Source.Instance;
        var roots = fixture.Source.PayloadRoots;
        ExtensionReleaseTrust? trust = null;
        await fixture.ExecuteAsync(async () =>
        {
            var source = fixture.Source;
            var layout = new RuntimeLayout(source.Instance);
            var task = Guid.NewGuid();
            await SaveTask(fixture, sink.Address, task);
            Import(fixture);
            Assert.Equal(File.ReadAllBytes(source.Configuration),
                File.ReadAllBytes(Assert.Single(Directory.GetFiles(layout.Profiles, "settings.json", SearchOption.AllDirectories))));
            using var store = fixture.Base.CreateCatalog();
            trust = new(new Dictionary<string, byte[]> { ["fixture-only"] = store.Signer.ExportSubjectPublicKeyInfo() },
                ExtensionCatalogFixture.MetadataRoot, [ExtensionCatalogFixture.Artifacts], 1, 1);
            using (var extension = new InstallRuntimeFixture(managedMode: "frontend", catalog: store, payloadRoots: source.PayloadRoots))
            {
                var frontend = await FrontendInstalledTests.OpenAsync(extension);
                try
                {
                    var image = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jC1sAAAAASUVORK5CYII=");
                    var id = ExtensionDocumentRows.Digest(image);
                    await frontend.InvokeAsync("image-write", Guid.NewGuid(), "runtime-layout", false, JsonSerializer.SerializeToUtf8Bytes(new
                    {
                        name = "settings", revision = 0, ids = new[] { id }, value = new { selected = id },
                        addition = new { type = "image/png", content = Convert.ToBase64String(image) }
                    }), () => { }, default, "application/json", null, default, default);
                    using var connection = DatabaseConnections.Open(source.Database.DatabasePath, readOnly: true, allowPooling: false);
                    Assert.NotNull(ExtensionDocumentRows.Read(connection, null, "fixture-plugin", "settings"));
                    Assert.Equal(image, ExtensionImageRows.Read(connection, null, "fixture-plugin", id).Content.ToArray());
                }
                finally { await extension.Activator.StopAllAsync(TimeSpan.FromSeconds(10)); }
                Directory.Move(extension.ActivationDirectory, extension.ActivationDirectory + "-previous");
                Directory.CreateDirectory(extension.ActivationDirectory);
            }
            await Run(fixture, sink, task, AutomationJudgementLanguage.JavaScript,
                "function nexusJudge(value) { return {outcome:value.isFinal?'succeeded':'unverified',reason:'fixture_js'}; }");
            Import(fixture);
            await Run(fixture, sink, task, AutomationJudgementLanguage.Python,
                "def nexus_judge(value):\n    return {'outcome':'succeeded' if value['isFinal'] else 'unverified','reason':'fixture_python'}\n");
            Assert.Equal(2, sink.Requests.Count);
            foreach (var legacy in new[] { "journals", "blobs", "domain-state" })
                Assert.False(Path.Exists(Path.Combine(source.Instance.RuntimeRoot, legacy)), legacy);
            Assert.Equal(new[] { layout.Database }, Directory.GetFiles(source.Instance.RuntimeRoot, "*.db", SearchOption.AllDirectories));
            Assert.Equal("wal", source.Database.ReadSettings().JournalMode);
            Assert.Equal(source.Instance.InstanceId, source.Database.BackupTo(Path.Combine(source.Root, "backup", "online.db")).InstanceId);
        });
        using (var lease = InstanceLease.Acquire(instance, new()))
        {
            var reopened = NexusStateDatabase.OpenCurrent(instance, lease);
            var records = new RunRecordStore(reopened).ReadPage(new(50, default, default, default, null, default, default, default,
                global::NexusPipeline.Core.Records.RecordScope.All)).Items;
            Assert.Equal(2, records.Count);
            Assert.All(records, record =>
            {
                Assert.NotNull(new RecordDisplayReader(instance, reopened, new()).Read(record.FinalAttempt.RunId));
                Assert.NotEmpty(new ExecutionRunReport(instance, reopened, new())
                    .ReadReport(record.FinalAttempt.RunId, record.FinalAttempt.AttemptId).Steps);
            });
            var index = RuntimeOperationRecovery.Recover(instance, new(), reopened, lease, roots);
            var resources = new ResourceLeaseManager(new HostLifecycle(index, TimeProvider.System));
            await using var runtime = new ExtensionRuntimeLifecycle(instance, reopened, lease, new(), roots, resources, index, new(),
                Assert.IsType<ExtensionReleaseTrust>(trust));
            runtime.ConfigurePorts(new(null, null, null, null, null, null, null, null, null, null));
            await runtime.StartAsync(default);
            var restored = Assert.Single(runtime.ReadStates());
            Assert.Equal("fixture-plugin", restored.ExtensionId);
            Assert.True(restored.IsInstalled);
            using var connection = DatabaseConnections.Open(reopened.DatabasePath, readOnly: true, allowPooling: false);
            Assert.NotNull(ExtensionDocumentRows.Read(connection, null, "fixture-plugin", "settings"));
            Assert.Single(ExtensionImageRows.List(connection, null, "fixture-plugin", "settings"));
        }
        await Rebuild(instance);
    }

    private static async Task Rebuild(RuntimeInstance instance)
    {
        var summaries = RunSummaryArchive.ReadForRebuild(instance, default).Select(pair => pair.Summary.Record).ToArray();
        Assert.Equal(2, summaries.Length);
        File.WriteAllBytes(new RuntimeLayout(instance).Database, [0, 1, 2]);
        using var lease = InstanceLease.Acquire(instance, new());
        var database = NexusStateDatabase.OpenCurrent(instance, lease);
        Assert.True(database.Recovery.RequiresConfirmation);
        await database.RebuildHistoryAsync(default);
        Assert.False(database.HistoryRebuildPending);
        Assert.Equal(summaries.OrderBy(item => item.FinalAttempt.RunId),
            new RunRecordStore(database).ReadPage(new(50, default, default, default, null, default, default, default, global::NexusPipeline.Core.Records.RecordScope.All)).Items.OrderBy(item => item.FinalAttempt.RunId));
        foreach (var legacy in new[] { "journals", "blobs", "domain-state" })
            Assert.False(Path.Exists(Path.Combine(instance.RuntimeRoot, legacy)), legacy);
    }

    private static void Import(AndroidRuntimeFixture fixture)
    {
        var source = fixture.Source;
        var catalog = source.Definitions.Read();
        var binding = catalog.Bindings.Single(item => item.Id == source.BindingA);
        var script = catalog.Scripts.Single(item => item.Id == source.ScriptId);
        var resource = GenericConfigurationPolicy.ResourceId(Assert.Single(script.ConfigurationPaths));
        var revision = new ProfileSnapshotService.Revisions(source.Instance, source.Database, new()).Read(new(binding.Id, resource))?.Revision ?? 0;
        var service = new ConfigurationImportService(source.Instance, source.Database, new(), source.Lease,
            fixture.Base.Resources, null);
        Assert.True(service.Import("local:runtime-layout", new(Guid.NewGuid(), binding.Id, binding.Revision,
            script.Revision, [new(resource, revision)]), DateTimeOffset.UtcNow, default, false, null, null).IsNew);
    }

    private static async Task SaveTask(AndroidRuntimeFixture fixture, Uri address, Guid task)
    {
        var source = fixture.Source;
        var catalog = new NotificationCatalogService(source.Instance, source.Database, source.Lease, fixture.Base.Resources, null);
        using var url = new SecretValue(new Uri(address, "hook").AbsoluteUri);
        await catalog.SaveAsync(Guid.NewGuid(), "local:runtime-layout", 0, task, 0,
            new("Runtime flow", "", NotificationTaskKind.Webhook, true, NotificationChannelConfiguration.Default with
            {
                WebhookKind = NotificationWebhookKind.Generic, ScreenshotEnabled = true,
                WebhookTemplate = """{"image":{imageBase64},"text":{text}}"""
            }), [new(NotificationSecretField.WebhookUrl, 0, SecretDisposition.Set, url)], default);
    }

    private static async Task Run(AndroidRuntimeFixture fixture, NotificationHttpSink sink, Guid task,
        AutomationJudgementLanguage language, string script)
    {
        var source = fixture.Source;
        var priorRequests = sink.Requests.Count;
        var catalog = source.Definitions.Read();
        var definition = catalog.Scripts.Single(item => item.Id == source.ScriptId) with { Judgement = new(language, [], [], script) };
        var binding = catalog.Bindings.Single(item => item.Id == source.BindingA) with { NotifyEnabled = true, NotificationTaskIds = [task] };
        var changes = new AutomationChanges(catalog.Revision, [], [definition], [], [binding], [], [], []);
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), AndroidRuntimeFixture.Subject, changes),
            changes, DateTimeOffset.UtcNow);
        var accepted = fixture.Service.Start(Guid.NewGuid(), AndroidRuntimeFixture.Subject,
            source.Request(new BindingTarget(source.BindingA)), DateTimeOffset.UtcNow);
        var receipt = await fixture.RunAsync();
        Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
        Assert.Equal(BusinessOutcome.Succeeded, receipt.Facts.Business);
        Assert.True(File.Exists(fixture.Marker + ".pre"));
        Assert.True(File.Exists(fixture.Marker + ".main"));
        Assert.True(File.Exists(fixture.Marker + ".post"));
        await using var runtime = new NotificationRuntime(source.Instance, source.Database, new(), source.Lease,
            fixture.Base.Resources, new(source.Instance, source.Database, source.Lease, fixture.Base.Resources, fixture.Base.Index, new()),
            NotificationWebhookEndpoints.LocalSink(sink.Address), TimeProvider.System);
        runtime.OnCommitted(receipt);
        var directory = RunFileLocation.FromJournal(source.Instance, source.Database, new(), accepted.JournalId)!.Directory;
        Assert.True(File.Exists(Path.Combine(directory, "run.json")));
        Assert.NotEmpty(Directory.GetFiles(directory, "*.log"));
        Assert.NotEmpty(Directory.GetFiles(directory, "*.meta.jsonl"));
        var image = Assert.Single(RunImageIndex.Read(source.Instance, receipt.Facts.RunId, receipt.Facts.AttemptId));
        Assert.EndsWith(".png", image.RelativePath);
        Assert.True(File.Exists(RunImageIndex.PathFor(source.Instance, image.RelativePath!)));
        Assert.True((await runtime.RunPassAsync(default)).Progress);
        Assert.Equal(priorRequests + 1, sink.Requests.Count);
    }
}
