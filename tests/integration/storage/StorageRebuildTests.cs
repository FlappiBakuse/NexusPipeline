using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Maintenance;
using System.Collections.Immutable;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Notifications;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Notifications;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using NexusPipeline.Platform.Records;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class StorageRebuildTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoresVersionedCredentialsAndPreservesUnownedCiphertext(bool corrupt)
    {
        var root = OwnedRoot();
        var instance = new InstanceRoot(new()).OpenOrCreate(root);
        var layout = new RuntimeLayout(instance);
        var currentKey = new SecretFieldKey("test-extension", Guid.NewGuid(), "credential");
        var clearedKey = new SecretFieldKey("test-extension", Guid.NewGuid(), "credential");
        using var value = new SecretValue("credential rebuild fixture");
        SecretFieldStatus current;
        using (var lease = InstanceLease.Acquire(instance, new()))
        {
            var store = new SecretFieldStore(instance, RuntimeStorage.Initialize(instance, lease), null);
            current = await store.ApplyAsync(Guid.NewGuid(), currentKey, 0, SecretDisposition.Set, value, default);
            await store.ApplyAsync(Guid.NewGuid(), clearedKey, 0, SecretDisposition.Set, value, default);
            await store.ApplyAsync(Guid.NewGuid(), clearedKey, 1, SecretDisposition.Clear, null, default);
        }
        var payloads = Path.Combine(root, "secrets", "payloads");
        var live = Assert.Single(Directory.GetFiles(payloads, $"{current.SecretId:D}-*.dpapi"));
        var bytes = File.ReadAllBytes(live);
        var unknown = Path.Combine(payloads, $"{Guid.NewGuid():D}-{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))}.dpapi");
        File.WriteAllBytes(unknown, bytes);
        RemoveDatabase(layout);
        if (corrupt) File.WriteAllText(layout.Database, "bad database fixture");
        else File.Delete(layout.StateReceipt);

        await RuntimeStorageTests.WithHost(root, async address =>
        {
            using var client = new HttpClient { BaseAddress = address };
            using var response = JsonDocument.Parse(await client.GetStringAsync("/control/v1/status"));
            RequireGates(response.RootElement.GetProperty("storage"));
        });
        using var reopened = InstanceLease.Acquire(instance, new());
        var state = RuntimeStorage.Initialize(instance, reopened);
        Assert.Equal(corrupt ? "database_corrupt" : "database_missing", state.Recovery.Reason);
        Assert.True(state.Recovery.RequiresConfirmation);
        Assert.Equal(bytes, File.ReadAllBytes(live));
        Assert.Equal(bytes, File.ReadAllBytes(unknown));
        var recovered = new SecretFieldStore(instance, state, null);
        var (content, id, revision) = await recovered.ReadVersionedAsync(currentKey, default);
        using var material = Assert.IsType<SecretValue>(content);
        material.Use(chars => Assert.True(chars.SequenceEqual("credential rebuild fixture")));
        Assert.Equal(current.SecretId, id);
        Assert.Equal(current.Revision, revision);
        var cleared = await recovered.ReadVersionedAsync(clearedKey, default);
        Assert.Null(cleared.Content);
        Assert.Null(cleared.SecretId);
        Assert.Equal(2, cleared.Revision);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("old-database")]
    [InlineData("old-database-with-marker")]
    public async Task RestoresNotificationBindingAndReconcilesPublishedConfiguration(string fault)
    {
        var instance = new InstanceRoot(new()).OpenOrCreate(OwnedRoot());
        var layout = new RuntimeLayout(instance);
        var document = Path.Combine(layout.Config, NotificationConfigDocument.FileName);
        var task = Guid.NewGuid();
        var input = new NotificationTaskInput("task", "", NotificationTaskKind.Webhook, true, NotificationChannelConfiguration.Default);
        using var url = new SecretValue("https://notification-fixture.invalid/restored");
        using var oldSecret = new SecretValue("cleared credential");
        var backup = Path.Combine(instance.RuntimeRoot, "previous.db");
        Guid publication;
        PhysicalObjectIdentity beforeIdentity;
        byte[] before;
        using (var lease = InstanceLease.Acquire(instance, new()))
        {
            var database = RuntimeStorage.Initialize(instance, lease);
            var index = new StartupJournalRecovery(instance, new(), database,
                new(Path.Combine(instance.RuntimeRoot, "host"), Path.Combine(instance.RuntimeRoot, "extensions")), null).Recover(lease);
            var service = new NotificationCatalogService(instance, database, lease, new(new(index, TimeProvider.System)), index, new(), null);
            Assert.False(database.CheckpointPassive().Busy);
            File.Copy(layout.Database, backup);
            _ = await service.SaveAsync(Guid.NewGuid(), "fixture", 0, task, 0, input,
                [new(NotificationSecretField.WebhookUrl, 0, SecretDisposition.Set, url),
                 new(NotificationSecretField.WebhookSecret, 0, SecretDisposition.Set, oldSecret)], default);
            before = File.ReadAllBytes(document);
            beforeIdentity = PhysicalObjectIdentity.Read(document);
            _ = await service.SaveAsync(Guid.NewGuid(), "fixture", 1, task, 1, input with { Name = "confirmed" },
                [new(NotificationSecretField.WebhookSecret, 1, SecretDisposition.Clear, null)], default);
            using var connection = database.Open();
            publication = Guid.Parse((string)DatabaseConnections.Scalar(connection,
                "SELECT publication_id FROM notification_config_publication WHERE singleton=1;"));
        }
        var after = File.ReadAllBytes(document);
        RemoveDatabase(layout);
        var marker = Path.Combine(layout.Config, RuntimeConfigStore.PendingFile);
        if (fault.StartsWith("old-database", StringComparison.Ordinal)) File.Move(backup, layout.Database);
        if (fault == "corrupt") File.WriteAllBytes(layout.Database, "corrupt notification state"u8.ToArray());
        if (fault == "old-database-with-marker")
            File.WriteAllBytes(marker, RuntimeDocumentFile.Encode(new
            {
                revision = Guid.NewGuid(), publicationId = publication, notificationPublication = true,
                targets = new[] { new { fileName = NotificationConfigDocument.FileName, before = ConfigFingerprint.Hash(before),
                    after = ConfigFingerprint.Hash(after), identity = beforeIdentity } }
            }));

        using var reopen = InstanceLease.Acquire(instance, new());
        var state = RuntimeStorage.Initialize(instance, reopen);
        using var config = new RuntimeConfigStore(instance, watch: false, beforeCapture: null);
        Assert.Empty(config.Read(true).Diagnostics);
        Assert.False(File.Exists(marker));
        Assert.Equal(after, File.ReadAllBytes(document));
        var saved = NotificationConfigDocument.Read(instance);
        Assert.Equal("confirmed", Assert.Single(saved.Tasks).Name);
        var statuses = new SecretFieldStore(instance, state, null).ReadNotificationStates(task, null, null);
        var active = statuses[NotificationSecretField.WebhookUrl];
        Assert.True(active.IsReadable);
        Assert.Equal(saved.SecretId(task, NotificationSecretField.WebhookUrl), active.SecretId);
        using var reader = state.Open();
        var payload = SecretFieldStore.ReadPayload(reader, null, active.SecretId!.Value, false);
        using var material = new SecretPayloadFiles(instance, new()).Read(payload,
            SecretFieldKey.NotificationTask(instance.InstanceId, task, NotificationSecretField.WebhookUrl));
        material.Use(chars => Assert.True(chars.SequenceEqual("https://notification-fixture.invalid/restored")));
        var cleared = statuses[NotificationSecretField.WebhookSecret];
        Assert.False(cleared.IsConfigured);
        Assert.Equal(2, cleared.Revision);
        SecretFieldStore.VerifyInventory(state);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IsolatesDamagedPluginAssetOrRegistry(bool corruptRegistry)
    {
        var root = OwnedRoot();
        var instance = new InstanceRoot(new()).OpenOrCreate(root);
        using (var lease = InstanceLease.Acquire(instance, new())) _ = RuntimeStorage.Initialize(instance, lease);
        var layout = new RuntimeLayout(instance);
        var good = Path.Combine(layout.Data, "plugins", "good-fixture", "settings.json");
        var bad = Path.Combine(layout.Data, "plugins", "bad-fixture", "settings.json");
        Directory.CreateDirectory(Path.GetDirectoryName(good)!);
        Directory.CreateDirectory(Path.GetDirectoryName(bad)!);
        File.WriteAllBytes(good, """{"fixture":true}"""u8.ToArray());
        File.WriteAllBytes(bad, "["u8.ToArray());
        var registered = new[] { Entry("bad-fixture"), Entry("good-fixture") };
        var digest = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(registered, RuntimeDocumentFile.Json));
        var seal = WindowsDataProtection.Transform(digest,
            Encoding.UTF8.GetBytes($"nexus.extensions.registry/1/{instance.InstanceId:D}"), protect: true, maximumOutputBytes: 1048576);
        if (corruptRegistry) seal[0] ^= 1;
        var registry = Path.Combine(root, "extensions", "registry.json");
        var registryBytes = RuntimeDocumentFile.Encode(new { version = 1, format = "nexus.extensions.installations",
            instanceId = instance.InstanceId, installed = registered, seal });
        File.WriteAllBytes(registry, registryBytes);
        RemoveDatabase(layout);
        File.WriteAllBytes(layout.Database, "broken extension state"u8.ToArray());

        await RuntimeStorageTests.WithHost(root, async address =>
        {
            using var client = new HttpClient { BaseAddress = address };
            using var response = JsonDocument.Parse(await client.GetStringAsync("/control/v1/status"));
            var storage = response.RootElement.GetProperty("storage");
            RequireGates(storage);
            Assert.Contains(storage.GetProperty("diagnostics").EnumerateArray(), diagnostic =>
                diagnostic.GetProperty("fileName").GetString() == (corruptRegistry ? "extensions/registry.json" : "plugins/bad-fixture/settings.json"));
            using var database = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
            using var query = DatabaseConnections.Command(database, null,
                "SELECT count(*) FROM extension_documents WHERE extension_id=$0;", "good-fixture");
            Assert.Equal(corruptRegistry ? 0L : 1L, query.ExecuteScalar());
            query.Parameters[0].Value = "bad-fixture";
            Assert.Equal(0L, query.ExecuteScalar());
        });
        Assert.Equal("["u8.ToArray(), File.ReadAllBytes(bad));
        Assert.Equal(registryBytes, File.ReadAllBytes(registry));

        static RegisteredExtension Entry(string id)
        {
            var digest = new string('a', 64);
            return new(id, false, Guid.NewGuid(), new(null, new(id, id, "1.0.0", "managed-code", "0.18.0", "0.18.0",
                "https://fixture.invalid/" + id, 1, digest, digest), BlobReference.Content(digest, 1)));
        }
    }

    [Fact]
    public void RebuildsCaseDistinctProfilesForTwoAccountsAfterRename()
    {
        using var fixture = new ExecutionAdmissionFixture(specialized: true, saved: false);
        var source = fixture.Source;
        var catalog = source.Definitions.Read();
        var script = catalog.Scripts.Single(item => item.Id == source.ScriptId);
        var first = Assert.Single(script.ConfigurationPaths);
        var root = catalog.Roots.Single(item => item.Id == first.RootId);
        var paths = new[] { first, new AutomationPath(root.Id, "uppercase.json") };
        string[] names = ["group:01", "Group:01"];
        var edit = new AutomationChanges(catalog.Revision, [], [script with
        {
            ConfigurationPaths = paths.ToImmutableArray(),
            AdapterResources = names.Select((id, index) =>
                new AutomationAdapterResource(id, index, "", 1, ConfigurationSyntax.Json, new([], [], []))).ToImmutableArray()
        }], [], [], [], [], []);
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "fixture", edit), edit, DateTimeOffset.UtcNow);
        catalog = source.Definitions.Read();
        script = catalog.Scripts.Single(item => item.Id == source.ScriptId);
        var importer = new ConfigurationImportService(source.Instance, source.Database, new(), source.Lease, fixture.Resources, null, null);
        var expected = new Dictionary<ConfigurationAddress, string>();
        foreach (var binding in catalog.Bindings.Where(item => item.Id == source.BindingA || item.Id == source.BindingB))
        {
            for (var i = 0; i < paths.Length; i++)
            {
                var content = $"{{\"value\":\"{binding.UserId:D}-{i}\"}}";
                File.WriteAllText(Path.Combine(root.Path, paths[i].RelativePath), content);
                expected.Add(new(binding.Id, names[i]), content);
            }
            var request = new ConfigurationImportRequest(Guid.NewGuid(), binding.Id, binding.Revision, script.Revision,
                names.Select(id => new ConfigurationImportResource(id, 0)).ToImmutableArray());
            Assert.Equal(2, importer.Import("fixture", request, DateTimeOffset.UtcNow, default, false, null, null).Items.Length);
        }
        var renamed = catalog.Users.Single(item => item.Id == source.UserA) with { Name = "Renamed account" };
        var rename = new AutomationChanges(catalog.Revision, [], [script with { Name = "Renamed script" }], [renamed], [], [], [], []);
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "fixture", rename), rename, DateTimeOffset.UtcNow);
        source.Lease.Dispose();
        var layout = new RuntimeLayout(source.Instance);
        RemoveDatabase(layout);
        File.WriteAllBytes(layout.Database, "broken profile state"u8.ToArray());
        using var reopened = InstanceLease.Acquire(source.Instance, new());
        var state = RuntimeStorage.Initialize(source.Instance, reopened);
        var snapshots = new ConfigurationRevisionStore(source.Instance, state, new());
        foreach (var (address, content) in expected)
        {
            var saved = Assert.IsType<ConfigurationRevision>(snapshots.Read(address));
            Assert.Equal(1, saved.Revision);
            using var stream = snapshots.OpenCurrentFile(saved, Assert.Single(saved.Tree.Entries));
            using var reader = new StreamReader(stream);
            Assert.Equal(content, reader.ReadToEnd());
            snapshots.FreezeProfileContent(saved, default);
        }
    }

    [Fact]
    public void PreparesARunDirectlyFromARebuiltProfile()
    {
        using var fixture = new ConfigurationRunFixture(transparentProfile: true);
        var instance = fixture.Source.Instance;
        Assert.NotEmpty(Directory.EnumerateFiles(new RuntimeLayout(instance).Profiles, "tasks.json", SearchOption.AllDirectories));
        var execution = fixture.Execution.Plan;
        fixture.Execution.Dispose();
        fixture.Lease.Dispose();
        RemoveDatabase(new(instance));
        using var lease = InstanceLease.Acquire(instance, new());
        var database = RuntimeStorage.Initialize(instance, lease);
        var index = new StartupJournalRecovery(instance, new(), database,
            new(fixture.Source.Root, Path.Combine(instance.RuntimeRoot, "extensions")), null).Recover(lease);
        var resources = new ResourceLeaseManager(new(index, TimeProvider.System));
        var preparation = new ConfigurationRunPreparation(instance, database, new(), lease, resources);
        using var owner = Assert.IsType<ResourceOperationLease>(resources.TryAcquire(fixture.Owner,
            preparation.Claims(execution, fixture.StepId, fixture.Request)).Lease);
        using var prepared = preparation.Prepare(owner, fixture.Owner, execution, fixture.StepId, fixture.Request, default);
        var candidate = prepared.Use(items => Assert.Single(items).Plan.Candidate.Snapshot);
        using var combined = JsonDocument.Parse(fixture.Read(candidate));
        Assert.Equal(17, combined.RootElement.GetProperty("count").GetInt32());
        Assert.True(combined.RootElement.GetProperty("tasks").GetProperty("one").GetBoolean());
        fixture.VerifyOriginal();
    }

    [Fact]
    public async Task IsolatesCorruptSecretPayloadAcrossRebuildAndReconcilesAfterRepair()
    {
        var root = OwnedRoot();
        var instance = new InstanceRoot(new()).OpenOrCreate(root);
        var layout = new RuntimeLayout(instance);
        var healthyKey = new SecretFieldKey("test-extension", Guid.NewGuid(), "credential");
        var brokenKey = new SecretFieldKey("test-extension", Guid.NewGuid(), "credential");
        var extraKey = new SecretFieldKey("test-extension", Guid.NewGuid(), "credential");
        using var healthyVal = new SecretValue("healthy-secret-value");
        using var brokenVal = new SecretValue("broken-secret-value");
        using var extraVal = new SecretValue("extra-secret-value");
        SecretFieldStatus brokenStatus;
        using (var lease = InstanceLease.Acquire(instance, new()))
        {
            var store = new SecretFieldStore(instance, RuntimeStorage.Initialize(instance, lease), null);
            _ = await store.ApplyAsync(Guid.NewGuid(), healthyKey, 0, SecretDisposition.Set, healthyVal, default);
            brokenStatus = await store.ApplyAsync(Guid.NewGuid(), brokenKey, 0, SecretDisposition.Set, brokenVal, default);
        }
        var payloads = Path.Combine(root, "secrets", "payloads");
        var brokenFile = Assert.Single(Directory.GetFiles(payloads, $"{brokenStatus.SecretId:D}-*.dpapi"));
        var originalBrokenBytes = File.ReadAllBytes(brokenFile);
        File.WriteAllText(brokenFile, "corrupted-bytes");
        RemoveDatabase(layout);

        using (var lease = InstanceLease.Acquire(instance, new()))
        {
            var state = RuntimeStorage.Initialize(instance, lease);
            Assert.Contains(state.StorageDiagnostics, d => d.Code == "secret_binding_payload_unverified");
            var store = new SecretFieldStore(instance, state, null);
            var (healthyContent, _, healthyRev) = await store.ReadVersionedAsync(healthyKey, default);
            using var hMat = Assert.IsType<SecretValue>(healthyContent);
            hMat.Use(chars => Assert.True(chars.SequenceEqual("healthy-secret-value")));
            Assert.Equal(1, healthyRev);
            var brokenRead = await store.ReadVersionedAsync(brokenKey, default);
            Assert.Null(brokenRead.Content);
            // Writing another field must NOT stamp the manifest as fully reconciled while brokenKey is still pending.
            _ = await store.ApplyAsync(Guid.NewGuid(), extraKey, 0, SecretDisposition.Set, extraVal, default);
        }

        // Repair the corrupt .dpapi file and restart: brokenKey must now reconcile cleanly!
        File.WriteAllBytes(brokenFile, originalBrokenBytes);
        using (var lease = InstanceLease.Acquire(instance, new()))
        {
            var state = RuntimeStorage.Initialize(instance, lease);
            Assert.Empty(state.StorageDiagnostics);
            var store = new SecretFieldStore(instance, state, null);
            var (repairedContent, _, repairedRev) = await store.ReadVersionedAsync(brokenKey, default);
            using var rMat = Assert.IsType<SecretValue>(repairedContent);
            rMat.Use(chars => Assert.True(chars.SequenceEqual("broken-secret-value")));
            Assert.Equal(1, repairedRev);
        }
    }

    [Fact]
    public void IsolatesNullFieldsInProfileManifestWithoutCrashingStartup()
    {
        var root = OwnedRoot();
        var instance = new InstanceRoot(new()).OpenOrCreate(root);
        var layout = new RuntimeLayout(instance);
        var badDir = Path.Combine(layout.Profiles, ".manifests", Guid.NewGuid().ToString("D"), "res");
        Directory.CreateDirectory(badDir);
        File.WriteAllText(Path.Combine(badDir, "manifest.json"),
            $"{{\"instanceId\":\"{instance.InstanceId:D}\",\"publication\":{{\"id\":\"{Guid.NewGuid():D}\",\"address\":null,\"relativePath\":null,\"fileName\":\"a.json\",\"version\":{{\"revision\":1,\"contract\":null}},\"tree\":null}}}}");

        using var lease = InstanceLease.Acquire(instance, new());
        var state = RuntimeStorage.Initialize(instance, lease);
        Assert.Contains(state.StorageDiagnostics, d => d.Code == "configuration_profile_recovery_unverified");
    }

    [Fact]
    public async Task HistoryRebuildCompletionPulsesScheduleChangedAfterEarlyConfirmation()
    {
        var root = OwnedRoot();
        var instance = new InstanceRoot(new()).OpenOrCreate(root);
        var layout = new RuntimeLayout(instance);
        using (var lease = InstanceLease.Acquire(instance, new()))
            _ = RuntimeStorage.Initialize(instance, lease);
        RemoveDatabase(layout);
        File.WriteAllText(layout.Database, "corrupt");

        using var reopened = InstanceLease.Acquire(instance, new());
        var state = RuntimeStorage.Initialize(instance, reopened);
        Assert.True(state.HistoryRebuildPending);
        state.ConfirmRecovery();
        var observed = state.ScheduleChanged.Observe();
        await state.RebuildHistoryAsync(default);
        Assert.False(state.HistoryRebuildPending);
        Assert.True(observed.IsCompletedSuccessfully);
    }

    [Fact]
    public void RebuiltHistoricalRunsDoNotTripNotificationRegistration()
    {
        var root = OwnedRoot();
        var instance = new InstanceRoot(new()).OpenOrCreate(root);
        using var lease = InstanceLease.Acquire(instance, new());
        var state = RuntimeStorage.Initialize(instance, lease);
        var now = DateTimeOffset.UtcNow;
        var facts = new NexusPipeline.Core.Execution.AttemptFacts(Guid.NewGuid(), Guid.NewGuid(), 1,
            NexusPipeline.Core.Execution.EngineOutcome.Unknown, NexusPipeline.Core.Execution.BusinessOutcome.Unverified,
            NexusPipeline.Core.Execution.LifecycleOutcome.Cancelled, NexusPipeline.Core.Execution.RecoveryOutcome.Restored,
            "execution_cancel_requested");
        var record = new NexusPipeline.Core.Records.CompletedRunRecord(Guid.NewGuid(), Guid.NewGuid(), now, 1000, facts, global::NexusPipeline.Core.Records.RecordDurationKind.Measured, global::NexusPipeline.Core.Records.EndTimeKind.MeasuredTerminal);
        state.Write((connection, transaction) =>
        {
            RunRecordStore.PublishInside(connection, transaction, record);
            return 0;
        }, false);

        var registration = new ExecutionNotificationRegistration(instance, state, new(), lease,
            new NexusPipeline.Platform.Execution.ExecutionRunFinality(instance, state, new()));
        Assert.False(registration.HasPending());
        Assert.Equal(0, registration.ReconcilePending(64, default));
    }

    private static void RequireGates(JsonElement storage)
    {
        Assert.Equal("recovery", storage.GetProperty("mode").GetString());
        Assert.False(storage.GetProperty("automaticScheduling").GetBoolean());
        Assert.False(storage.GetProperty("automaticNotifications").GetBoolean());
    }

    private static void RemoveDatabase(RuntimeLayout layout)
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(layout.Database + suffix);
    }

    private static string OwnedRoot() => Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!,
        "storage-rebuild-" + Guid.NewGuid().ToString("N"), "runtime");
}
