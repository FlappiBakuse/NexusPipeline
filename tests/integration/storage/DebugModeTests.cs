using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Records;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Core.Settings;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Host.Desktop;
using NexusPipeline.Host.Lifecycle;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Records;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;
using Xunit.Abstractions;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed partial class DebugModeTests(ITestOutputHelper output)
{
    [Fact]
    public void PreservesDiskPermissionThroughOrdinaryAndRepairPublications()
    {
        var instance = NewInstance();
        using var lease = InstanceLease.Acquire(instance, new());
        var database = RuntimeStorage.Initialize(instance, lease);
        var layout = new RuntimeLayout(instance);
        var path = Path.Combine(layout.Config, "settings.json");
        var defaults = File.ReadAllBytes(path);
        Assert.Equal(defaults, HostSettingsDocument.Encode(HostSettings.Default, false));
        var settings = new HostSettingsStore(database);
        Assert.Equal(0, settings.Read().Revision);
        SetPermission(instance);
        using var config = new RuntimeConfigStore(instance, false, null);
        Assert.True(config.Read(true).DebugEnabled);
        Assert.False(config.Read(true).Files["settings.json"].TryGetProperty("debug", out _));

        var before = settings.Read();
        var values = before.Values with { Locale = HostLocale.EnUs };
        var change = new HostSettingsChange(before.Revision, values);
        var operation = HostSettingsStore.Identity(Guid.NewGuid(), "test:debug", change);
        var saved = settings.Commit(operation, change, DateTimeOffset.UtcNow);
        Assert.True(saved.IsNew);
        Assert.Equal(saved.Saved.Revision, settings.Read().Revision);
        Assert.Equal(saved.Saved.Revision, settings.ReadRevision(saved.Saved.Revision).Revision);
        Assert.False(settings.Commit(operation, change, DateTimeOffset.UtcNow).IsNew);
        Assert.Equal(HostSettingsDocument.Encode(values, true), File.ReadAllBytes(path));

        var recovery = new NexusPipeline.Core.Configuration.RecoveryIndex();
        recovery.PublishVerified(0, 1, []);
        var resources = new ResourceLeaseManager(new HostLifecycle(recovery, TimeProvider.System));
        var service = new HostSettingsService(instance, database, lease, resources,
            new(values.Desktop.Mode, values.Service, values.Updates.PluginSource, default), null);
        var nextService = values.Service with { WebPort = 18371 };
        var serviceResult = service.SaveService(Guid.NewGuid(), "test:debug", saved.Saved.Revision, nextService, DateTimeOffset.UtcNow);
        values = serviceResult.Saved.Values;
        var preference = new HostSettingsChange(serviceResult.Saved.Revision, values with { Extensions = [new("game-checkin", false)] });
        var preferenceResult = settings.Commit(HostSettingsStore.Identity(Guid.NewGuid(), "test:debug", preference), preference, DateTimeOffset.UtcNow);
        values = preferenceResult.Saved.Values;
        var repair = config.Read(true);
        using var forbidden = JsonDocument.Parse(HostSettingsDocument.Encode(values, true));
        Assert.Throws<RuntimeConfigValidationException>(() => config.Save(repair.Revision,
            new Dictionary<string, JsonElement> { ["settings.json"] = forbidden.RootElement }, overwrite: true));
        var after = config.Save(repair.Revision, new Dictionary<string, JsonElement> { ["settings.json"] = repair.Files["settings.json"] }, false);
        Assert.True(after.DebugEnabled);
        Assert.Equal(HostSettingsDocument.Encode(values, true), File.ReadAllBytes(path));
        Assert.True(DebugExtensionFixtures.MayActivate("game-checkin"));
        Assert.True(DebugExtensionFixtures.MayActivate("game-activities"));
        Assert.True(DebugExtensionFixtures.MayActivate("custom-wallpaper"));
        Assert.False(DebugExtensionFixtures.MayActivate("game-maa"));
    }

    [Theory]
    [InlineData("false", false, false)]
    [InlineData("{\"enabled\":false}", true, false)]
    [InlineData("{\"enabled\":true}", true, true)]
    [InlineData("{\"enabled\":true,\"enabled\":false}", false, false)]
    [InlineData("{\"enabled\":true,\"unexpected\":false}", false, false)]
    [InlineData("{\"enabled\":\"true\"}", false, false)]
    public void DiagnosesInvalidDiskPermission(string debug, bool valid, bool enabled)
    {
        var instance = NewInstance();
        using var lease = InstanceLease.Acquire(instance, new());
        _ = RuntimeStorage.Initialize(instance, lease);
        var settings = Encoding.UTF8.GetString(HostSettingsDocument.Encode(HostSettings.Default, false)).TrimEnd();
        File.WriteAllText(Path.Combine(new RuntimeLayout(instance).Config, "settings.json"), settings[..^1] + ",\"debug\":" + debug + "}\n");
        using var store = new RuntimeConfigStore(instance, false, null);
        var read = store.Read(true);
        Assert.Equal(valid, !read.SettingsInvalid);
        Assert.Equal(enabled, read.DebugEnabled);
        if (!valid) Assert.Contains(read.Diagnostics, issue => issue.FileName == "settings.json");
    }

    [Theory]
    [InlineData("archiving")]
    [InlineData("publishing")]
    [InlineData("active")]
    [InlineData("restoring")]
    public void ResumesInterruptedPublicationOrRestoration(string stage)
    {
        var instance = NewInstance();
        var layout = new RuntimeLayout(instance);
        var real = Path.Combine(layout.Profiles, "original.dat");
        var secrets = Path.Combine(instance.RuntimeRoot, "secrets", "marker");
        using (var lease = InstanceLease.Acquire(instance, new()))
        {
            _ = RuntimeStorage.Initialize(instance, lease);
            SetPermission(instance);
            File.WriteAllText(real, "original profile");
            File.WriteAllText(secrets, "original secret marker");
            File.WriteAllText(Path.Combine(layout.HostLogs, "test.log"), "host log");
            File.WriteAllText(Path.Combine(layout.DesktopProfile, "test.json"), "desktop settings");
        }
        var coordinator = new DebugRuntimeCoordinator(instance);
        var initial = Start(instance, coordinator);
        var phase = Enum.Parse<DebugStoragePhase>(stage, ignoreCase: true);
        var interruption = new DebugRuntimeCoordinator(instance, current =>
        {
            if (phase == current) throw new OperationCanceledException("test interrupted publication");
        });
        _ = coordinator.Request(initial, DebugProfile.Empty, 600, DebugSeedMode.Fixed, Guid.NewGuid());
        if (phase != DebugStoragePhase.Restoring) Assert.Throws<OperationCanceledException>(() => Start(instance, interruption));
        if (phase == DebugStoragePhase.Publishing) File.Delete(Path.Combine(layout.Config, "settings.json"));
        var empty = Start(instance, coordinator);
        Assert.Equal(DebugProfile.Empty, empty.ActiveProfile);
        Assert.False(File.Exists(real));
        Assert.False(File.Exists(secrets));
        Assert.NotNull(empty.BackupSummary);
        Assert.Equal("host log", File.ReadAllText(Path.Combine(layout.HostLogs, "test.log")));
        Assert.Equal("desktop settings", File.ReadAllText(Path.Combine(layout.DesktopProfile, "test.json")));
        var backup = Path.Combine(instance.RuntimeRoot, "debug-backup", "real", "data", "profiles", "original.dat");
        Assert.Equal("original profile", File.ReadAllText(backup));

        _ = coordinator.Request(empty, DebugProfile.Light, 600, DebugSeedMode.Fixed, Guid.NewGuid());
        var light = Start(instance, coordinator);
        Assert.Equal(DebugProfile.Light, light.ActiveProfile);
        Assert.Equal("original profile", File.ReadAllText(backup));
        _ = coordinator.Request(light, DebugProfile.Off, 600, DebugSeedMode.Fixed, Guid.NewGuid());
        if (phase == DebugStoragePhase.Restoring) Assert.Throws<OperationCanceledException>(() => Start(instance, interruption));
        var restored = Start(instance, coordinator);
        Assert.Equal(DebugProfile.Off, restored.ActiveProfile);
        Assert.True(restored.DebugEnabled);
        Assert.Equal("original profile", File.ReadAllText(real));
        Assert.Equal("original secret marker", File.ReadAllText(secrets));
        Assert.False(File.Exists(backup));
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        Assert.Equal(NexusStateDatabase.SchemaDigest, DatabaseSchema.VerifyCatalog(connection, null));
    }

    [Fact]
    public void RestoresConfigurationProfilesWithExactFileAndDirectoryTimestamps()
    {
        RuntimeInstance instance;
        (ConfigurationAddress Address, string Path, string Fingerprint)[] profiles;
        using (var fixture = new PlanBuilderFixture())
        {
            instance = fixture.Instance;
            SetPermission(instance);
            var catalog = fixture.Definitions.Read();
            var script = catalog.Scripts.Single(item => item.Id == fixture.ScriptId);
            var resource = GenericConfigurationPolicy.ResourceId(Assert.Single(script.ConfigurationPaths));
            var root = new RuntimeLayout(instance).Profiles;
            profiles = catalog.Bindings.Where(binding => binding.ScriptId == script.Id).Select(binding =>
            {
                var account = catalog.Users.Single(user => user.Id == binding.UserId);
                var path = Path.Combine(root, RuntimeFileNames.ProfileDirectory(account.Name, account.Id),
                    RuntimeFileNames.ProfileDirectory(script.Name, script.Id), RuntimeFileNames.EncodeResourceId(resource));
                return (new ConfigurationAddress(binding.Id, resource), path, Assert.IsType<string>(ConfigurationFileTree.Fingerprint(path)));
            }).ToArray();
            Assert.Equal(3, profiles.Length);
            AssertReads(fixture.Database);
        }

        var directory = new RuntimeLayout(instance).Profiles;
        var times = LastWrites(directory);
        var coordinator = new DebugRuntimeCoordinator(instance);
        _ = coordinator.Request(Start(instance, coordinator), DebugProfile.Light, 600, DebugSeedMode.Fixed, Guid.NewGuid());
        var simulated = Start(instance, coordinator);
        Assert.Equal(DebugProfile.Light, simulated.ActiveProfile);
        var archive = Path.Combine(instance.RuntimeRoot, "debug-backup", "real", "data", "profiles");
        Assert.Equal(times, LastWrites(archive));

        _ = coordinator.Request(simulated, DebugProfile.Off, 600, DebugSeedMode.Fixed, Guid.NewGuid());
        Assert.Equal(DebugProfile.Off, Start(instance, coordinator).ActiveProfile);
        Assert.Equal(times, LastWrites(directory));
        using var lease = InstanceLease.Acquire(instance, new());
        AssertReads(RuntimeStorage.Initialize(instance, lease));

        void AssertReads(NexusStateDatabase database)
        {
            var revisions = new ConfigurationRevisionStore(instance, database, new());
            foreach (var profile in profiles)
            {
                Assert.Equal(profile.Fingerprint, ConfigurationFileTree.Fingerprint(profile.Path));
                var saved = Assert.IsType<ConfigurationRevision>(revisions.Read(profile.Address));
                using var content = revisions.OpenCurrentFile(saved, Assert.Single(saved.Tree.Entries));
                using var reader = new StreamReader(content);
                Assert.Equal("{\"fixture\":true}", reader.ReadToEnd());
            }
        }

        static (string Path, long Ticks)[] LastWrites(string root) => Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
            .Prepend(root).Select(path => (Path.GetRelativePath(root, path), Directory.GetLastWriteTimeUtc(path).Ticks))
            .Concat(Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Select(path => (Path.GetRelativePath(root, path), File.GetLastWriteTimeUtc(path).Ticks)))
            .OrderBy(item => item.Item1, StringComparer.Ordinal).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoresWhenPermissionIsRemoved(bool deleteSettings)
    {
        var instance = NewInstance();
        var coordinator = Enable(instance);
        var key = new SecretFieldKey("fixture-extension", Guid.NewGuid(), "token");
        const string fixtureValue = "isolated debug archive fixture";
        string ciphertextName;
        byte[] ciphertext;
        using (var lease = InstanceLease.Acquire(instance, new()))
        {
            var state = RuntimeStorage.Initialize(instance, lease);
            using var secret = new SecretValue(fixtureValue);
            var store = new SecretFieldStore(instance, state, null);
            var saved = await store.ApplyAsync(Guid.NewGuid(), key, 0, SecretDisposition.Set, secret, default);
            ciphertextName = $"{saved.SecretId:D}.dpapi";
            ciphertext = File.ReadAllBytes(Path.Combine(instance.RuntimeRoot, "secrets", ciphertextName));
        }
        var live = Path.Combine(instance.RuntimeRoot, "secrets", ciphertextName);
        _ = coordinator.Request(Start(instance, coordinator), DebugProfile.Empty, 600, DebugSeedMode.Fixed, Guid.NewGuid());
        Assert.Equal(DebugProfile.Empty, Start(instance, coordinator).ActiveProfile);
        Assert.False(File.Exists(live));
        Assert.Equal(ciphertext, File.ReadAllBytes(Path.Combine(instance.RuntimeRoot, "debug-backup", "real", "secrets", ciphertextName)));
        var path = Path.Combine(new RuntimeLayout(instance).Config, "settings.json");
        if (deleteSettings) File.Delete(path);
        else File.WriteAllBytes(path, HostSettingsDocument.Encode(HostSettings.Default, false));
        var restored = Start(instance, coordinator);
        Assert.Equal(DebugProfile.Off, restored.ActiveProfile);
        Assert.False(restored.DebugEnabled);
        Assert.Equal(HostSettingsDocument.Encode(HostSettings.Default, false), File.ReadAllBytes(path));
        Assert.Equal(ciphertext, File.ReadAllBytes(live));
        using var restoredLease = InstanceLease.Acquire(instance, new());
        var restoredStore = new SecretFieldStore(instance, RuntimeStorage.Initialize(instance, restoredLease), null);
        using var value = await restoredStore.ReadAsync(key, default);
        value.Use(chars => Assert.True(chars.SequenceEqual(fixtureValue)));
    }

    [Fact]
    public void PublishesPluginDocumentAndImageThroughExistingStorage()
    {
        var instance = NewInstance();
        using var lease = InstanceLease.Acquire(instance, new());
        var database = RuntimeStorage.Initialize(instance, lease);
        const string id = "game-activities";
        var directory = Path.Combine(instance.RuntimeRoot, "extensions", id, "debug-fixtures");
        Directory.CreateDirectory(Path.Combine(directory, "images"));
        var image = Convert.FromBase64String(DebugSimulationData.PngBase64);
        File.WriteAllBytes(Path.Combine(directory, "images", "cover.png"), image);
        File.WriteAllText(Path.Combine(directory, "light.json"), """
            {"format":"nexus.extension.debug-fixtures","version":1,"extensionId":"game-activities",
             "documents":[{"name":"tasks","content":{"asset":"cover-1"}}],
             "images":[{"assetId":"cover-1","contentType":"image/png","file":"images/cover.png"}]}
            """);
        DebugExtensionFixtures.LoadFixture(database, id, directory, DebugProfile.Light);
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        var saved = ExtensionDocumentRows.Read(connection, null, id, "tasks", database.ExtensionAssets);
        Assert.NotNull(saved);
        var asset = Assert.Single(ExtensionImageRows.List(connection, null, id, "tasks"));
        using var content = JsonDocument.Parse(saved.Json);
        Assert.Equal(asset.Id, content.RootElement.GetProperty("asset").GetString());
        Assert.Equal(image, ExtensionImageRows.Read(connection, null, id, asset.Id, database.ExtensionAssets).Content.ToArray());
    }

    [Theory]
    [InlineData("none")]
    [InlineData("enabled")]
    [InlineData("off")]
    [InlineData("disabled")]
    [InlineData("removed-member")]
    public async Task PublishesInstalledFixturesOrRestoresRealDataAfterFailure(string recovery)
    {
        var enabled = recovery == "enabled";
        var validFixture = recovery is "none" or "enabled";
        var catalog = new ExtensionCatalogFixture();
        var trust = new ExtensionReleaseTrust(
            new Dictionary<string, byte[]> { ["fixture-only"] = catalog.Signer.ExportSubjectPublicKeyInfo() },
            ExtensionCatalogFixture.MetadataRoot, [ExtensionCatalogFixture.Artifacts], 100, 100);
        var instance = catalog.Instance;
        var roots = new PayloadApplyRoots(Path.Combine(Path.GetDirectoryName(instance.RuntimeRoot)!, "host-payload"),
            Path.Combine(instance.RuntimeRoot, "extensions"));
        Directory.CreateDirectory(roots.HostPayloadRoot);
        var layout = new RuntimeLayout(instance);
        var settings = Path.Combine(layout.Config, "settings.json");
        var marker = Path.Combine(layout.Profiles, "real-profile.txt");
        File.WriteAllText(marker, "real profile");
        ExtensionInstalledMetadata original;
        HostSettings values;
        using (var installed = new InstallRuntimeFixture(savedEnabled: enabled, managedMode: "return", catalog: catalog, payloadRoots: roots,
            managedPayloadEdit: root =>
            {
                var fixtures = Directory.CreateDirectory(Path.Combine(root, "debug-fixtures"));
                var version = validFixture ? 1 : 2;
                File.WriteAllText(Path.Combine(fixtures.FullName, "light.json"), $$"""
                    {"format":"nexus.extension.debug-fixtures","version":{{version}},"extensionId":"fixture-plugin",
                     "documents":[{"name":"tasks","content":{"sample":true} }],"images":[]}
                    """);
            }))
        {
            _ = await installed.Session().ApplyAsync(installed.Prepared, default);
            installed.Prepared.Dispose(); installed.Verified.Dispose(); installed.Root.Dispose();
            original = new ExtensionInstalledEvidence(instance, catalog.Database, catalog.Contracts, roots).ReadCurrent("fixture-plugin")!.Metadata;
            values = new HostSettingsStore(catalog.Database).Read().Values;
            File.WriteAllBytes(settings, HostSettingsDocument.Encode(values, true));
        }
        var coordinator = new DebugRuntimeCoordinator(instance);
        var initial = Start(instance, coordinator);
        var request = coordinator.Request(initial, DebugProfile.Light, 600, DebugSeedMode.Fixed, Guid.NewGuid());
        if (!validFixture)
        {
            Assert.Equal("debug_extension_fixture_invalid", Assert.Throws<IOException>(() => Start(instance, coordinator)).Message);
            Assert.False(File.Exists(marker));
            if (recovery == "off")
            {
                coordinator.Cancel(request);
                _ = coordinator.Request(initial with { ActiveProfile = DebugProfile.Light }, DebugProfile.Off,
                    600, DebugSeedMode.Fixed, Guid.NewGuid());
            }
            else if (recovery == "removed-member") File.WriteAllBytes(settings, HostSettingsDocument.Encode(values, false));
            else
            {
                var permissionJson = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(settings))!;
                permissionJson["debug"]!["enabled"] = false;
                File.WriteAllText(settings, permissionJson.ToJsonString());
            }
            var restored = Start(instance, coordinator);
            Assert.Equal(DebugProfile.Off, restored.ActiveProfile);
            Assert.Equal(recovery == "off", restored.DebugEnabled);
            Assert.Equal(HostSettingsDocument.Encode(values, recovery == "off"), File.ReadAllBytes(settings));
            Assert.Equal("real profile", File.ReadAllText(marker));
            Assert.False(Directory.Exists(Path.Combine(instance.RuntimeRoot, "debug-backup", "real")));
            using var restoredDatabase = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
            Assert.Equal(NexusStateDatabase.SchemaDigest, DatabaseSchema.VerifyCatalog(restoredDatabase, null));
            return;
        }
        var session = Start(instance, coordinator);
        using var lease = InstanceLease.Acquire(instance, new());
        lease.BindDebugSession(session);
        var database = RuntimeStorage.Initialize(instance, lease);
        var current = new ExtensionInstalledEvidence(instance, database, new(), roots).ReadCurrent("fixture-plugin");
        Assert.Equal(original, current?.Metadata);
        Assert.Equal(enabled, Assert.Single(new HostSettingsStore(database).Read().Values.Extensions).Enabled);
        var recoveryIndex = new NexusPipeline.Core.Configuration.RecoveryIndex();
        var resources = new ResourceLeaseManager(new HostLifecycle(recoveryIndex, TimeProvider.System));
        await using var runtime = new ExtensionRuntimeLifecycle(instance, database, lease, new(), roots, resources,
            recoveryIndex, new ExecutionProviderRegistry(), trust);
        var listed = Assert.Single(runtime.ReadStates());
        Assert.True(listed.IsInstalled);
        Assert.Equal(enabled, listed.DesiredEnabled);
        Assert.Null(listed.ActivationId);
        Assert.Equal(enabled ? "debug_simulation_readonly" : null, listed.UnavailableReason);
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        var document = ExtensionDocumentRows.Read(connection, null, "fixture-plugin", "tasks", database.ExtensionAssets);
        Assert.NotNull(document);
        using var json = JsonDocument.Parse(document.Json);
        Assert.True(json.RootElement.GetProperty("sample").GetBoolean());
    }

    [Theory]
    [InlineData("Light", 6, 2, 0)]
    [InlineData("Heavy", 5, 2, 1)]
    public void ProjectsInstalledSpecialistsWithoutInventingActivation(string profileName, int running, int disabled, int damaged)
    {
        string[] ids = ["maa-framework", "bettergi", "march7th", "okww", "maaend", "maas", "baah", "zzzonedragon", "oknte"];
        var activeId = Guid.NewGuid();
        var general = new ExtensionRuntimeState("game-checkin", 1, true, true, activeId, null) { IsUnofficial = true };
        var installed = ids.Select(id => new ExtensionRuntimeState(id, 1, true, true, null, null)
            { IsUnofficial = true, Kind = id == "maa-framework" ? "managed-code" : "data-specialized",
                Capabilities = id == "maa-framework" ? ["task.adapt", "execution.drive"] : [] }).Append(general).ToArray();
        var states = DebugSimulationExtensions.Project(Enum.Parse<DebugProfile>(profileName), installed);
        var specialists = states.Where(item => item.ExtensionId != general.ExtensionId).ToArray();
        Assert.Equal(running, specialists.Count(item => item.DesiredEnabled && item.UnavailableReason == "debug_simulation_readonly"));
        Assert.Equal(disabled, specialists.Count(item => !item.DesiredEnabled && item.UnavailableReason is null));
        Assert.Equal(damaged, specialists.Count(item => item.DesiredEnabled && item.UnavailableReason == "extension_files_changed"));
        Assert.Single(specialists, item => item.DesiredEnabled && item.UnavailableReason == "extension_startup_activation_failed");
        Assert.InRange(states.Count(item => item.IsUnofficial), 1, 2);
        Assert.All(specialists, item => Assert.Null(item.ActivationId));
        Assert.Equal(general with { IsUnofficial = false }, states.Single(item => item.ExtensionId == general.ExtensionId));
        var subset = DebugSimulationExtensions.Project(Enum.Parse<DebugProfile>(profileName), installed.Take(8).ToArray());
        Assert.True(subset.Count(item => item.UnavailableReason == "debug_simulation_readonly") > subset.Count / 2);
        Assert.Equal(installed, DebugSimulationExtensions.Project(DebugProfile.Off, installed).ToArray());
        Assert.Equal(installed, DebugSimulationExtensions.Project(DebugProfile.Empty, installed).ToArray());
    }

    [Fact]
    public async Task GeneratesSpecializedScriptsOnlyForTheInstalledThirdPartyAdapter()
    {
        using var fixture = new ExtensionCatalogFixture();
        var instance = fixture.Instance;
        var roots = new PayloadApplyRoots(PhysicalPathPolicy.RuntimeApplicationDirectory(), Path.Combine(instance.RuntimeRoot, "extensions"));
        using (var installed = new InstallRuntimeFixture(savedEnabled: false, catalog: fixture, payloadRoots: roots))
            _ = await installed.Session().ApplyAsync(installed.Prepared, default);

        SetPermission(instance);
        var coordinator = new DebugRuntimeCoordinator(instance);
        var off = Start(instance, coordinator);
        var index = new NexusPipeline.Core.Configuration.RecoveryIndex();
        var resources = new ResourceLeaseManager(new HostLifecycle(index, TimeProvider.System));
        using (var realLease = InstanceLease.Acquire(instance, new()))
        {
            realLease.BindDebugSession(off);
            var real = RuntimeStorage.Initialize(instance, realLease);
            await using var realRuntime = new ExtensionRuntimeLifecycle(instance, real, realLease, new(), roots, resources,
                index, new ExecutionProviderRegistry(), null);
            var realAdapter = Assert.Single(realRuntime.ReadStates());
            Assert.True(realAdapter.IsInstalled);
            Assert.False(realAdapter.DesiredEnabled);
            Assert.Null(realAdapter.ActivationId);
            Assert.Null(realAdapter.UnavailableReason);
        }
        _ = coordinator.Request(off, DebugProfile.Light, 600, DebugSeedMode.Fixed, Guid.NewGuid());
        var simulated = Start(instance, coordinator);
        using var lease = InstanceLease.Acquire(instance, new());
        lease.BindDebugSession(simulated);
        var database = RuntimeStorage.Initialize(instance, lease);
        var catalog = new AutomationDefinitionStore(database).Read();
        var specialized = catalog.Scripts.Where(script => script.Kind == AutomationKind.Specialized).ToArray();
        Assert.NotEmpty(specialized);
        Assert.All(specialized, script => Assert.Equal("fixture-plugin", script.ExtensionId));
        await using var runtime = new ExtensionRuntimeLifecycle(instance, database, lease, new(), roots, resources,
            index, new ExecutionProviderRegistry(), null);
        var adapter = Assert.Single(runtime.ReadStates());
        Assert.True(adapter.IsInstalled && adapter.DesiredEnabled);
        Assert.Equal("debug_simulation_readonly", adapter.UnavailableReason);
        Assert.Null(adapter.ActivationId);
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        var summaries = ReadSimulationRuns(connection).Select(run => RunSummaryArchive.ReadIndexed(instance, run)!).ToArray();
        AssertSimulationReports(catalog, summaries);
        Assert.Contains(summaries.SelectMany(summary => summary.Attempts).SelectMany(attempt => attempt.Report.Steps)
            .SelectMany(step => step.Tasks), task => task.Title == "执行专项任务");
    }

    [Theory]
    [InlineData("Light", 600)]
    [InlineData("Heavy", 600)]
    [InlineData("Heavy", 2000)]
    public void PublishesSimulationHistoryThroughRealReaders(string profileName, int historyScale)
    {
        var profile = Enum.Parse<DebugProfile>(profileName);
        var heavy = profile == DebugProfile.Heavy;
        var count = heavy ? historyScale : 35;
        var instance = NewInstance();
        var coordinator = Enable(instance);
        _ = coordinator.Request(Start(instance, coordinator), profile, historyScale, DebugSeedMode.Fixed, Guid.NewGuid());
        var watch = Stopwatch.StartNew();
        var session = Start(instance, coordinator);
        output.WriteLine($"{profile} ({count} runs) publication: {watch.Elapsed.TotalMilliseconds:F0} ms");
        Assert.Equal(profile, session.ActiveProfile);
        using var lease = InstanceLease.Acquire(instance, new());
        lease.BindDebugSession(session);
        var database = RuntimeStorage.Initialize(instance, lease);
        var automation = new AutomationDefinitionStore(database).Read();
        AutomationCatalogPolicy.Validate(automation);
        Assert.All(automation.Scripts, script =>
        {
            Assert.Equal(AutomationKind.Generic, script.Kind);
            Assert.Null(script.ExtensionId);
        });
        Assert.Equal(heavy ? 28 : 5, automation.Queues.Length);
        Assert.Equal(heavy ? 30 : 7, automation.Scripts.Length);
        Assert.Equal(heavy ? 36 : 5, automation.Users.Length);
        Assert.Equal(heavy ? 110 : 8, automation.Bindings.Length);
        Assert.Equal(heavy ? 14 : 5, automation.EmulatorGroups.Length);
        Assert.Equal(heavy ? 52 : 13, automation.EmulatorInstances.Length);
        Assert.Contains(automation.Scripts, script => script.Limits.StallTimeoutSeconds == 0);
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        Assert.Equal((long)count, DatabaseConnections.Scalar(connection, "SELECT count(*) FROM run_records;"));
        Assert.Equal(heavy ? 450L : 27L, DatabaseConnections.Scalar(connection, "SELECT count(*) FROM notification_deliveries;"));
        var reader = new DailyOutcomeReader(database, TimeProvider.System);
        var stats = reader.ReadScripts(automation.Scripts.Select(script => script.Id));
        Assert.Equal(15, stats.Dates.Length);
        Assert.True(stats.Items.Count(item => item.Succeeded.Zip(item.Failed).Count(day => day.First + day.Second > 0) > 1) >= (heavy ? 26 : 5));
        Assert.True(stats.Items.Count(item => item.Succeeded.Sum() > 0 && item.Failed.Sum() > 0) >= 3);
        var outage = stats.Items.Single(item => item.Id == automation.Scripts.Single(script => script.Order == 3).Id);
        Assert.All(outage.Failed[^5..^1], day => Assert.True(day > 0));
        Assert.True(outage.Succeeded[..^5].Sum() > 0);
        var unused = stats.Items.Single(item => item.Id == automation.Scripts.Single(script => script.Order == 6).Id);
        Assert.Equal(0, unused.Succeeded.Sum() + unused.Failed.Sum());
        var notifications = reader.ReadNotifications(ReadNotificationTaskIds(connection));
        var totals = Enumerable.Range(0, 15).Select(day => notifications.Items.Sum(item => item.Succeeded[day] + item.Failed[day])).ToArray();
        Assert.All(totals, day => Assert.InRange(day, 1, heavy ? 60 : 4));

        var runs = ReadSimulationRuns(connection);
        Assert.Equal(count, runs.Length);
        var summaries = runs.Select(run => RunSummaryArchive.ReadIndexed(instance, run)!).ToArray();
        AssertSimulationReports(automation, summaries);
        AssertSimulationInventory(instance, database, connection, summaries);
        var selected = heavy ? new[] { 0, 49, 149, count / 2, 499, count - 1 }.Distinct() : Enumerable.Range(0, count);
        foreach (var index in selected) AssertSimulationMedia(instance, database, summaries[index]);
        AssertSimulationMedia(instance, database, summaries.First(summary => summary.Attempts.Count == 2));
    }

    private static Guid[] ReadSimulationRuns(Microsoft.Data.Sqlite.SqliteConnection connection)
    {
        using var command = DatabaseConnections.Command(connection, null, "SELECT run_id FROM run_records ORDER BY ended_at_utc_ticks DESC,run_id DESC;");
        using var rows = command.ExecuteReader();
        var ids = new List<Guid>();
        while (rows.Read()) ids.Add(Guid.Parse(rows.GetString(0)));
        return ids.ToArray();
    }

    private static Guid[] ReadNotificationTaskIds(Microsoft.Data.Sqlite.SqliteConnection connection)
    {
        using var command = DatabaseConnections.Command(connection, null, "SELECT DISTINCT task_id FROM notification_deliveries;");
        using var rows = command.ExecuteReader();
        var ids = new List<Guid>();
        while (rows.Read()) ids.Add(Guid.Parse(rows.GetString(0)));
        return ids.ToArray();
    }

    private static void AssertSimulationReports(AutomationCatalog catalog, RunSummary[] summaries)
    {
        var scripts = catalog.Scripts.ToDictionary(script => script.Id);
        var attempts = summaries.SelectMany(summary => summary.Attempts).ToArray();
        Assert.Contains(summaries, summary => summary.Attempts.Select(item => item.Facts.Business)
            .SequenceEqual([BusinessOutcome.Failed, BusinessOutcome.Succeeded]));
        foreach (var attempt in attempts)
        {
            Assert.NotEqual("debug_sample", attempt.Facts.ReasonCode);
            var step = Assert.Single(attempt.Report.Steps);
            Assert.NotEqual("debug_sample", step.ReasonCode);
            Assert.NotEqual("debug_sample", Assert.Single(step.Invocations).ReasonCode);
            if (scripts[Guid.Parse(step.ScriptId)].Kind == AutomationKind.Specialized) Assert.True(step.Tasks.Count >= 4);
            else Assert.Empty(step.Tasks);
        }
        var tasks = attempts.SelectMany(attempt => attempt.Report.Steps).SelectMany(step => step.Tasks).ToArray();
        if (catalog.Scripts.All(script => script.Kind == AutomationKind.Generic))
        {
            Assert.Empty(tasks);
            return;
        }
        AssertSimulationTaskContract(tasks);
        Assert.Contains(tasks, task => task.CompletionKind == "inapplicable" && task.State == "succeeded");
        Assert.Contains(tasks, task => task.CompletionKind == "notExecuted" && task.State == "unknown");
    }

    private static void AssertSimulationMedia(RuntimeInstance instance, NexusStateDatabase database, RunSummary summary)
    {
        var run = summary.Record.FinalAttempt.RunId;
        Assert.Equal(summary.Display!.TargetName, new RecordDisplayReader(instance, database, new()).Read(run)!.TargetName);
        var receipts = new AttemptHistoryReader(database, instance).ReadPage(new(run, 0, 5)).Items;
        Assert.Equal(summary.Attempts.Select(item => item.Facts), receipts.Select(item => item.Facts));
        var logs = new ExecutionLogReader(instance, database, new());
        var catalog = new LogCatalogReader(instance, database);
        var images = new ImageCatalogReader(instance, database);
        foreach (var item in summary.Attempts)
        {
            var attempt = item.Facts.AttemptId;
            Assert.Equal(item.Facts.Ordinal, logs.ReadArchivedReport(run, attempt).Ordinal);
            var log = Assert.Single(catalog.ReadPage(new(run, attempt, -1, 5)).Items);
            var description = logs.Describe(log.Key);
            Assert.Equal(log.SnapshotSha256, description.SnapshotSha256);
            Assert.True(description.IsComplete);
            using var text = new StreamReader(logs.OpenOriginal(log.Key, description.SnapshotSha256));
            var content = text.ReadToEnd();
            Assert.True(content.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length >= 4);
            Assert.Contains("OCR", content);
            Assert.Contains("exitCode=", content);
            if (item.Facts.Business != BusinessOutcome.Succeeded) Assert.Contains(description.Parts, part => part.Source == "standardError");
            var image = Assert.Single(images.ReadPage(new(run, attempt, -1, 5)).Items);
            using var original = images.OpenOriginal(image.Key, image.ResultSha256);
            var header = new byte[24]; original.ReadExactly(header);
            Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, header[..8]);
            Assert.Equal(image.Width, BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(16, 4)));
            Assert.Equal(image.Height, BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(20, 4)));
            Assert.True(image.Width >= 320 && image.Height >= 180);
        }
    }

    [Theory]
    [InlineData("Empty")]
    [InlineData("Light")]
    public async Task LocalStateAndSimulationFeedFollowTheActiveGeneration(string profile)
    {
        var instance = NewInstance();
        var coordinator = Enable(instance);
        _ = coordinator.Request(Start(instance, coordinator), Enum.Parse<DebugProfile>(profile), 600, DebugSeedMode.Fixed, Guid.NewGuid());
        _ = Start(instance, coordinator);
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = new HttpClient { BaseAddress = address };
            using (var state = await Json(client, "/control/v1/debug/state"))
            {
                Assert.True(state.RootElement.GetProperty("debugEnabled").GetBoolean());
                Assert.Equal(profile.ToLowerInvariant(), state.RootElement.GetProperty("activeProfile").GetString());
            }
            using (var config = await Json(client, "/control/v1/runtime/storage"))
            {
                var settings = config.RootElement.GetProperty("files").GetProperty("settings.json");
                Assert.False(settings.TryGetProperty("debug", out _));
                var revision = config.RootElement.GetProperty("revision").GetString();
                using var rejectedRepair = await client.PostAsJsonAsync("/control/v1/runtime/storage/config", new
                { expectedRevision = revision, changes = new Dictionary<string, object> { ["settings.json"] = new { debug = new { enabled = false } } } });
                Assert.Equal(HttpStatusCode.BadRequest, rejectedRepair.StatusCode);
                using var saved = await client.PostAsJsonAsync("/control/v1/runtime/storage/config", new
                { expectedRevision = revision, changes = new Dictionary<string, JsonElement> { ["settings.json"] = settings } });
                saved.EnsureSuccessStatusCode();
            }
            await AssertBlocked(client, $"/control/v1/execution/start/{Guid.NewGuid():D}", new
            { format = "nexus.control.execution-selection", version = 1, expectedCatalogRevision = 0, expectedSettingsRevision = 0,
                target = new { kind = "queue", queueId = Guid.NewGuid() } });
            await AssertBlocked(client, "/control/v1/notifications/test", new
            { format = "nexus.control.notification-command", version = 1, action = "test", operationId = Guid.NewGuid(),
                expectedCatalogRevision = 0, expectedTaskRevision = 1, taskId = Guid.NewGuid() });
            await AssertBlocked(client, "/control/v1/extensions/local/scan", new { });
            using var enabled = await client.PostAsJsonAsync("/control/v1/debug/running", new { enabled = true, scene = "mid" });
            enabled.EnsureSuccessStatusCode();
            using var projection = await Json(client, "/control/v1/execution/active");
            var item = Assert.Single(projection.RootElement.GetProperty("items").EnumerateArray());
            await AssertAccountSummaries(client, projection.RootElement, profile == "Light");
            var run = item.GetProperty("runId").GetGuid(); var attempt = item.GetProperty("attemptId").GetGuid();
            using var sse = await client.GetAsync($"/control/v1/execution/runs/{run:D}/attempts/{attempt:D}/logs/step-1/main/events", HttpCompletionOption.ResponseHeadersRead);
            sse.EnsureSuccessStatusCode();
            using var stream = new StreamReader(await sse.Content.ReadAsStreamAsync());
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            using var tail = ParseLogEvent(await stream.ReadLineAsync(timeout.Token), "tail");
            var frame = Assert.Single(tail.RootElement.GetProperty("data").GetProperty("frames").EnumerateArray());
            Assert.Contains("ADB", Encoding.UTF8.GetString(frame.GetProperty("bytes").GetBytesFromBase64()));
            Assert.Equal("", await stream.ReadLineAsync(timeout.Token));
            using var update = ParseLogEvent(await stream.ReadLineAsync(timeout.Token), "frame");
            Assert.Contains("OCR", Encoding.UTF8.GetString(update.RootElement.GetProperty("data").GetProperty("bytes").GetBytesFromBase64()));
            using var disabled = await client.PostAsJsonAsync("/control/v1/debug/running", new { enabled = false, scene = "mid" });
            disabled.EnsureSuccessStatusCode();
            using var idle = await Json(client, "/control/v1/execution/active");
            Assert.Empty(idle.RootElement.GetProperty("items").EnumerateArray());
            Assert.True(idle.RootElement.GetProperty("revision").GetInt64() > projection.RootElement.GetProperty("revision").GetInt64());
            await AssertAccountSummaries(client, idle.RootElement, hasActive: false);
            using var hostileRequest = new HttpRequestMessage(HttpMethod.Get, "/control/v1/debug/state");
            hostileRequest.Headers.Add("Origin", "https://remote.example.invalid");
            using var denied = await client.SendAsync(hostileRequest);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        });
    }

    private static JsonDocument ParseLogEvent(string? line, string kind)
    {
        Assert.StartsWith("data: ", line);
        var document = JsonDocument.Parse(line![6..]);
        Assert.Equal(kind, document.RootElement.GetProperty("kind").GetString());
        return document;
    }

    [Theory]
    [InlineData("mid", "restored,running,pending,pending")]
    [InlineData("retry", "restored,running,pending,pending")]
    [InlineData("finish", "restored,restored,restored,running")]
    public void RunningProjectionMarksFinishedStepsAsRestored(string sceneName, string phases)
    {
        var projection = new DebugRunningProjection(() => AutomationCatalog.Empty);
        var scene = Enum.Parse<DebugRunningScene>(sceneName, ignoreCase: true);
        _ = projection.Set(true, scene);
        var run = Assert.Single(projection.Read().Items);
        var steps = run.Steps;
        Assert.Equal(phases.Split(','), steps.Select(step => step.Phase));
        AssertSimulationTaskContract(steps.SelectMany(step => step.Tasks).ToArray());
        Assert.All(steps.TakeWhile(step => step.Phase == "restored"), step =>
        {
            Assert.Equal("Succeeded", step.Engine);
            Assert.Equal("Succeeded", step.Business);
            Assert.Contains(step.Tasks, task => task.State == "succeeded");
            Assert.Contains(step.Tasks, task => task.CompletionKind == "satisfied");
            Assert.All(step.Tasks.Where(task => task.IsSelected), task => Assert.Equal("succeeded", task.State));
        });
        if (scene == DebugRunningScene.Retry)
        {
            var playback = projection.Observe(new(run.RunId, run.AttemptId, "step-2", RunLogRole.Main))!.Value.Log;
            var error = playback.Frame(3, 0)!;
            Assert.Equal("stderr", error.Source);
            Assert.Contains("120 秒", Encoding.UTF8.GetString(error.Bytes));
            Assert.Contains("第 2 次尝试", Encoding.UTF8.GetString(playback.Frame(4, error.Bytes.Length)!.Bytes));
        }
    }

    [Fact]
    public async Task PublishesSettingsRevisionWhenDiskPermissionIsRevoked()
    {
        var instance = NewInstance();
        _ = Enable(instance);
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = new HttpClient { BaseAddress = address };
            using var snapshot = await Json(client, "/control/v1/events/snapshot");
            var head = snapshot.RootElement;
            var original = head.GetProperty("state").GetProperty("settingsRevision").GetInt64();
            using var events = await client.GetAsync($"/control/v1/events?streamId={head.GetProperty("streamId").GetGuid():D}" +
                $"&afterSequence={head.GetProperty("sequence").GetInt64()}", HttpCompletionOption.ResponseHeadersRead);
            events.EnsureSuccessStatusCode();
            using var reader = new StreamReader(await events.Content.ReadAsStreamAsync());
            File.WriteAllBytes(Path.Combine(new RuntimeLayout(instance).Config, "settings.json"),
                HostSettingsDocument.Encode(HostSettings.Default, false));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var revision = original;
            while (revision == original && await reader.ReadLineAsync(timeout.Token) is { } line)
            {
                if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;
                using var update = JsonDocument.Parse(line[6..]);
                revision = update.RootElement.GetProperty("data").GetProperty("settingsRevision").GetInt64();
            }
            Assert.NotEqual(original, revision);
            using var disabled = await Json(client, "/control/v1/debug/state");
            Assert.False(disabled.RootElement.GetProperty("debugEnabled").GetBoolean());
        });
    }

    [Theory]
    [InlineData("desktop", true, "/#/settings", "/settings")]
    [InlineData("browser", false, "/history", "/history")]
    public void CarriesWindowVisibilityAndRouteThroughSuccessorStartup(string mode, bool visible, string route, string expectedRoute)
    {
        var desktop = Enum.Parse<DesktopMode>(mode, ignoreCase: true);
        var intent = new UpdateWindowIntent(desktop == DesktopMode.Desktop ? UpdateWindowMode.Desktop : UpdateWindowMode.Browser,
            visible, DebugColdRestart.NormalizeWindowRoute(route)!);
        var arguments = DebugColdRestart.WindowArguments(intent);
        Assert.True(DebugColdRestart.TryReadWindowArguments(arguments, out var resumed));
        var preferences = new DesktopPreferences(desktop, MinimizeToTray: true, OpenOnStartup: !visible);
        var startup = StartupProgress.WindowIntent(preferences, resumed, manual: false);
        Assert.Equal(intent.Mode, startup.Mode);
        Assert.Equal(visible, startup.Visible);
        Assert.Equal(expectedRoute, startup.Route);
        Assert.Null(DebugColdRestart.NormalizeWindowRoute("/#//remote.invalid"));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task FastBuildOnlyExcludesEmbeddedWebForTestHost(bool testHost, bool fastBuild)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "debug-build-" + Guid.NewGuid().ToString("N"));
        var web = Directory.CreateDirectory(Path.Combine(root, "web")).FullName;
        File.WriteAllText(Path.Combine(web, "index.html"), "<!doctype html>");
        var project = Path.Combine(root, "NexusPipeline.Host.csproj");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "fixtures", "NexusPipeline.Host.csproj"), project);
        var dotnet = Path.GetFullPath(Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), "..", "..", "..", "dotnet.exe"));

        async Task<(int ExitCode, string Output)> Run(string argument)
        {
            var start = new ProcessStartInfo(dotnet) { WorkingDirectory = root, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            start.Environment["DOTNET_ADD_GLOBAL_TOOLS_TO_PATH"] = "false";
            foreach (var option in new[] { "msbuild", project, "-nologo", argument, $"-p:NexusWebRoot={web}",
                $"-p:NexusTestHost={testHost.ToString().ToLowerInvariant()}", $"-p:NexusFastBuild={fastBuild.ToString().ToLowerInvariant()}" })
                start.ArgumentList.Add(option);
            using var process = Process.Start(start)!;
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            return (process.ExitCode, (await output).Trim() + await errors);
        }

        var items = await Run("-getItem:EmbeddedResource");
        Assert.True(items.ExitCode == 0, items.Output);
        using var evaluated = JsonDocument.Parse(items.Output);
        Assert.Equal(testHost && fastBuild ? 0 : 1,
            evaluated.RootElement.GetProperty("Items").GetProperty("EmbeddedResource").GetArrayLength());
        if (testHost) return;
        var invalid = await Run("-t:PrepareForBuild");
        Assert.NotEqual(0, invalid.ExitCode);
        Assert.Contains("NEXUS001: NexusFastBuild requires NexusTestHost=true.", invalid.Output);
    }

    [Fact]
    public async Task SwitchesProfilesInSuccessorProcessesAtTheSamePort()
    {
        var instance = NewInstance();
        _ = Enable(instance);
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = new HttpClient { BaseAddress = address, Timeout = TimeSpan.FromSeconds(5) };
            using var initial = await Json(client, "/control/v1/status");
            var originalPid = initial.RootElement.GetProperty("processId").GetInt32();
            var ownedPid = originalPid;
            try
            {
                ownedPid = await Switch(client, instance, ownedPid, "empty");
                Assert.NotEqual(originalPid, ownedPid);
                using (var state = await Json(client, "/control/v1/debug/state"))
                    Assert.Equal("empty", state.RootElement.GetProperty("activeProfile").GetString());
#if NEXUS_FAST_BUILD
                using (var plugins = await Json(client, "/control/v1/extensions"))
                {
                    var items = plugins.RootElement.GetProperty("items").EnumerateArray().ToArray();
                    Assert.Equal(14, items.Length);
                    Assert.Equal(new[] { "custom-wallpaper", "game-activities", "game-checkin" }, items
                        .Where(item => item.TryGetProperty("activationId", out var activation) && activation.ValueKind == JsonValueKind.String)
                        .Select(item => item.GetProperty("extensionId").GetString()).Order());
                }
#endif
                ownedPid = await Switch(client, instance, ownedPid, "empty", seedMode: "random");
                using (var state = await Json(client, "/control/v1/debug/state"))
                    Assert.Equal("random", state.RootElement.GetProperty("seedMode").GetString());
                ownedPid = await Switch(client, instance, ownedPid, "heavy");
                using (var unchanged = await client.PostAsJsonAsync("/control/v1/debug/profile", new
                    { profile = "heavy", historyScale = 600, seedMode = "fixed", regenerate = false }))
                {
                    Assert.Equal(HttpStatusCode.Conflict, unchanged.StatusCode);
                    using var rejection = JsonDocument.Parse(await unchanged.Content.ReadAsStringAsync());
                    Assert.Equal("debug_profile_unchanged", rejection.RootElement.GetProperty("code").GetString());
                }
                ownedPid = await Switch(client, instance, ownedPid, "heavy", historyScale: 2000);
                using (var state = await Json(client, "/control/v1/debug/state"))
                    Assert.Equal(2000, state.RootElement.GetProperty("historyScale").GetInt32());
                var mockPid = ownedPid;
                ownedPid = await Switch(client, instance, ownedPid, "off");
                Assert.NotEqual(mockPid, ownedPid);
                using (var state = await Json(client, "/control/v1/debug/state"))
                    Assert.Equal("off", state.RootElement.GetProperty("activeProfile").GetString());
                Assert.False(File.Exists(Path.Combine(instance.RuntimeRoot, "debug-backup", "state.json")));
            }
            finally
            {
                if (ownedPid != originalPid)
                {
                    await StopSuccessor(ownedPid);
                }
            }
        });
    }

#if NEXUS_FAST_BUILD
    [Theory]
    [InlineData("Light", 0)]
    [InlineData("Heavy", 1)]
    public async Task FastSimulationScriptsUseAvailableInstalledPayloads(string profileName, int damaged)
    {
        var instance = NewInstance();
        var coordinator = Enable(instance);
        _ = coordinator.Request(Start(instance, coordinator), Enum.Parse<DebugProfile>(profileName), 600, DebugSeedMode.Fixed, Guid.NewGuid());
        var simulated = Start(instance, coordinator);
        using var lease = InstanceLease.Acquire(instance, new());
        lease.BindDebugSession(simulated);
        var database = RuntimeStorage.Initialize(instance, lease);
        var roots = new PayloadApplyRoots(PhysicalPathPolicy.RuntimeApplicationDirectory(), Path.Combine(instance.RuntimeRoot, "extensions"));
        var index = new NexusPipeline.Core.Configuration.RecoveryIndex();
        var resources = new ResourceLeaseManager(new HostLifecycle(index, TimeProvider.System));
        await using var runtime = new ExtensionRuntimeLifecycle(instance, database, lease, new(), roots, resources,
            index, new ExecutionProviderRegistry(), null);
        var states = runtime.ReadStates();
        Assert.Equal(14, states.Count);
        var available = states.Where(item => item.IsInstalled && item.DesiredEnabled && item.UnavailableReason == "debug_simulation_readonly")
            .Select(item => item.ExtensionId).ToHashSet(StringComparer.Ordinal);
        Assert.Contains("maa-framework", available);
        Assert.Equal(damaged, states.Count(item => item.UnavailableReason == "extension_files_changed"));
        Assert.Single(states, item => item.UnavailableReason == "extension_startup_activation_failed");
        Assert.InRange(states.Count(item => !item.DesiredEnabled), 1, 2);
        Assert.InRange(states.Count(item => item.IsUnofficial), 1, 2);
        var catalog = new AutomationDefinitionStore(database).Read();
        var specialized = catalog.Scripts.Where(script => script.Kind == AutomationKind.Specialized).ToArray();
        Assert.NotEmpty(specialized);
        Assert.All(specialized, script => Assert.Contains(Assert.IsType<string>(script.ExtensionId), available));
    }
#endif

    [Fact]
    public async Task HidesDisabledStateDetailsAndRejectsDebugRoutesOnTheMcpListener()
    {
        var instance = NewInstance();
        using var portProbe = new TcpListener(IPAddress.Loopback, 0);
        portProbe.Start();
        var port = ((IPEndPoint)portProbe.LocalEndpoint).Port;
        portProbe.Stop();
        using (var lease = InstanceLease.Acquire(instance, new()))
        {
            _ = RuntimeStorage.Initialize(instance, lease);
            var defaults = HostSettings.Default;
            var settings = defaults with { Service = defaults.Service with { McpEnabled = true, McpPort = port } };
            File.WriteAllBytes(Path.Combine(new RuntimeLayout(instance).Config, "settings.json"), HostSettingsDocument.Encode(settings, false));
        }
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = new HttpClient { BaseAddress = address };
            using var state = await Json(client, "/control/v1/debug/state");
            var member = Assert.Single(state.RootElement.EnumerateObject());
            Assert.Equal("debugEnabled", member.Name);
            Assert.False(member.Value.GetBoolean());
            using var disabled = await client.PostAsJsonAsync("/control/v1/debug/profile", new { profile = "empty", historyScale = 600, seedMode = "fixed" });
            Assert.Equal(HttpStatusCode.NotFound, disabled.StatusCode);
            var mcp = new UriBuilder(address) { Port = port, Path = "/control/v1/debug/state" }.Uri;
            using var hidden = await client.GetAsync(mcp);
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
            Assert.DoesNotContain("activeProfile", await hidden.Content.ReadAsStringAsync());
        });
    }

    private static async Task<int> Switch(HttpClient client, RuntimeInstance instance, int oldPid, string profile,
        int historyScale = 600, string seedMode = "fixed")
    {
        using var admission = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var request = new { profile, historyScale, seedMode, regenerate = false };
        while (true)
        {
            using var response = await client.PostAsJsonAsync("/control/v1/debug/profile", request, admission.Token);
            var body = await response.Content.ReadAsStringAsync(admission.Token);
            using var reply = JsonDocument.Parse(body);
            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                Assert.NotEqual(Guid.Empty, reply.RootElement.GetProperty("operationId").GetGuid());
                Assert.Equal(instance.InstanceId, reply.RootElement.GetProperty("instanceId").GetGuid());
                Assert.Equal(profile, reply.RootElement.GetProperty("targetProfile").GetString());
                break;
            }
            Assert.True(response.StatusCode == HttpStatusCode.Conflict &&
                reply.RootElement.GetProperty("code").GetString() == "debug_switch_busy", $"{response.StatusCode}: {body}");
            await Task.Delay(TimeSpan.FromMilliseconds(250), admission.Token);
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        while (!deadline.IsCancellationRequested)
        {
            try
            {
                using var snapshot = await Json(client, "/control/v1/status");
                var pid = snapshot.RootElement.GetProperty("processId").GetInt32();
                if (pid != oldPid && snapshot.RootElement.GetProperty("instanceId").GetGuid() == instance.InstanceId) return pid;
            }
            catch (HttpRequestException) { }
            await Task.Delay(TimeSpan.FromMilliseconds(250), deadline.Token);
        }
        throw new IOException("test_debug_successor_not_ready");
    }

    private static async Task StopSuccessor(int pid)
    {
        Process process;
        try { process = Process.GetProcessById(pid); }
        catch (ArgumentException) { return; }
        using (process)
        {
            if (process.HasExited) return;
            Assert.Equal(Path.GetFullPath(Environment.GetEnvironmentVariable("NEXUS_TEST_HOST_EXE")!), process.MainModule!.FileName,
                ignoreCase: true);
            process.Kill();
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    private static async Task AssertBlocked(HttpClient client, string path, object value)
    {
        using var response = await client.PostAsJsonAsync(path, value);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(DebugSessionState.Blocked, error.RootElement.GetProperty("code").GetString());
    }

    private static async Task<JsonDocument> Json(HttpClient client, string path) => JsonDocument.Parse(await client.GetStringAsync(path));

    private static RuntimeInstance NewInstance() => new InstanceRoot(new()).OpenOrCreate(Path.Combine(
        Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "debug-mode-" + Guid.NewGuid().ToString("N"), "runtime"));

    private static DebugRuntimeCoordinator Enable(RuntimeInstance instance)
    {
        using var lease = InstanceLease.Acquire(instance, new());
        _ = RuntimeStorage.Initialize(instance, lease);
        SetPermission(instance);
        return new(instance);
    }

    private static void SetPermission(RuntimeInstance instance) => File.WriteAllBytes(
        Path.Combine(new RuntimeLayout(instance).Config, "settings.json"), HostSettingsDocument.Encode(HostSettings.Default, true));

    private static DebugSessionState Start(RuntimeInstance instance, DebugRuntimeCoordinator coordinator)
    {
        using var lease = InstanceLease.Acquire(instance, new());
        return coordinator.PrepareBeforeStartup(lease, installing: false);
    }
}
