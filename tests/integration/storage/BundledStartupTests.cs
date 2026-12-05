using NexusPipeline.Platform.Maintenance;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.IO.Compression;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Security.Cryptography;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class BundledStartupTests
{
    [Fact]
    public async Task PreservesRemovedDefault()
    {
        using var emulator = new BuiltExtensionInputs("emulator-support", "NEXUS_FORMAL_EMULATOR_PACKAGE_RECEIPT");
        using var screenshot = new BuiltExtensionInputs("live-screenshot", "NEXUS_PACKAGED_SCREENSHOT_RECEIPT");
        using var wallpaper = new BuiltExtensionInputs("custom-wallpaper", "NEXUS_PACKAGED_WALLPAPER_RECEIPT");
        await using var host = new FrontendHostFixture();
        await host.StartAsync(emulator, additional: [screenshot, wallpaper], defaultBundle: true);
        using var client = Client(host);
        using var state = JsonDocument.Parse(await client.GetStringAsync("/control/v1/extensions"));
        var items = state.RootElement.GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal(new[] { "emulator-support", "live-screenshot" }, items.Select(item => item.GetProperty("extensionId").GetString()!).Order());
        Assert.All(items, item => Assert.True(item.GetProperty("isInstalled").GetBoolean()));
        Assert.False(Directory.Exists(Path.Combine(host.Root, "host", "plugins")));
        Assert.False(Directory.Exists(Path.Combine(host.Root, "host", "package-info", "initial-extensions")));
        using (var connection = DatabaseConnections.Open(DatabaseLayout.RuntimePath(Path.Combine(host.Root, "runtime")), readOnly: true, allowPooling: true))
            Assert.Equal(1L, DatabaseConnections.Scalar(connection, "SELECT count(*) FROM initial_extension_state;"));
        var installedDates = Dates(state, "live-screenshot");
        Assert.Equal(installedDates.Created, installedDates.Updated);
        Assert.True(installedDates.Created <= DateTimeOffset.UtcNow);
        var emulatorDates = Dates(state, "emulator-support");
        var selected = Assert.Single(items, item => item.GetProperty("extensionId").GetString() == "live-screenshot");
        using var settings = JsonDocument.Parse(await client.GetStringAsync("/control/v1/settings"));
        var operation = Guid.NewGuid();
        using var accepted = await client.PostAsJsonAsync("/control/v1/extensions/apply", new
        {
            format = "nexus.control.extension-apply", version = 1, operationId = operation,
            command = new { action = "remove", extensionId = "live-screenshot",
                expectedInstalledRevision = selected.GetProperty("installedRevision").GetInt64(),
                expectedSettingsRevision = settings.RootElement.GetProperty("saved").GetProperty("revision").GetInt64(),
                catalog = (object?)null, candidate = (object?)null }
        });
        Assert.True(accepted.IsSuccessStatusCode, await accepted.Content.ReadAsStringAsync());
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        while (true)
        {
            using var result = JsonDocument.Parse(await client.GetStringAsync("/control/v1/extensions/operations/" + operation, deadline.Token));
            if (result.RootElement.GetProperty("outcome").GetString() == "removed") break;
            await Task.Delay(50, deadline.Token);
        }
        await host.ChangeStoppedAsync(root =>
        {
            using (var connection = DatabaseConnections.Open(DatabaseLayout.RuntimePath(root), false, true))
            using (var command = DatabaseConnections.Command(connection, null, "DELETE FROM initial_extension_state;"))
                Assert.Equal(1, command.ExecuteNonQuery());
            var info = Path.Combine(host.Root, "host", "package-info");
            Directory.CreateDirectory(info);
            File.WriteAllText(Path.Combine(info, "recipe.json"), "{\"packageKind\":\"update\",\"bundledFiles\":[]}");
        });
        using var restarted = Client(host);
        using var after = JsonDocument.Parse(await restarted.GetStringAsync("/control/v1/extensions"));
        var removed = Assert.Single(after.RootElement.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("extensionId").GetString() == "live-screenshot");
        Assert.False(removed.GetProperty("isInstalled").GetBoolean());
        Assert.Equal(JsonValueKind.Null, removed.GetProperty("metadata").ValueKind);
        Assert.Equal(emulatorDates, Dates(after, "emulator-support"));
        Assert.DoesNotContain(after.RootElement.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("extensionId").GetString() == "custom-wallpaper");
        await host.ReinstallBundleAsync();
        using var restoredClient = Client(host);
        using var restored = JsonDocument.Parse(await restoredClient.GetStringAsync("/control/v1/extensions"));
        var restoredItem = Assert.Single(restored.RootElement.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("extensionId").GetString() == "live-screenshot");
        Assert.True(restoredItem.GetProperty("isInstalled").GetBoolean());
        Assert.True(restoredItem.GetProperty("installedRevision").GetInt64() > removed.GetProperty("installedRevision").GetInt64());
        var restoredDates = Dates(restored, "live-screenshot");
        Assert.Equal(installedDates.Created, restoredDates.Created);
        Assert.True(restoredDates.Updated > installedDates.Updated);
        emulator.VerifyUnchanged(); screenshot.VerifyUnchanged(); wallpaper.VerifyUnchanged();
    }

    [Fact]
    public Task RefreshesExplicitBundle() => RefreshBundleAsync(develop: false);

    [Fact(DisplayName = "The Test Host Imports A Signed Local Develop Bundle At The Same Version And Retains Settings")]
    public Task RefreshesDevelopBundle() => RefreshBundleAsync(develop: true);

    private static async Task RefreshBundleAsync(bool develop)
    {
        using var emulator = develop ? null : new BuiltExtensionInputs("emulator-support", "NEXUS_FORMAL_EMULATOR_PACKAGE_RECEIPT");
        using var screenshot = develop ? null : new BuiltExtensionInputs("live-screenshot", "NEXUS_PACKAGED_SCREENSHOT_RECEIPT");
        await using var host = new FrontendHostFixture();
        await host.StartAsync(emulator, additional: screenshot is null ? [] : [screenshot], defaultBundle: !develop, bundleInstall: develop,
            controlledPackage: develop ? owner => new("data-specialized", catalog: owner) : null);
        var extensionId = develop ? "fixture-plugin" : "emulator-support";
        using var client = Client(host);
        using var before = JsonDocument.Parse(await client.GetStringAsync("/control/v1/extensions"));
        var revision = Revision(before, extensionId);
        var originalDates = develop ? default : Dates(before, extensionId);
        var settings = await client.GetStringAsync("/control/v1/settings");
        var channel = develop ? "develop" : "stable";
        var version = develop ? "0.5.0" : "0.5.1";
        var bundle = Path.Combine(host.Root, "installation-bundle");
        var catalog = JsonNode.Parse(File.ReadAllBytes(Path.Combine(bundle, "catalog.json")))!;
        var entry = catalog["entries"]!.AsArray().Single(item => item!["extensionId"]!.GetValue<string>() == extensionId)!;
        var archive = Path.Combine(bundle, entry["artifactName"]!.GetValue<string>() + "-" + entry["packageVersion"]!.GetValue<string>() + ".zip");
        var refreshedMember = develop ? "adapter/main.js" : "fixture-refresh.txt";
        var refreshedContent = develop ? "return { refreshed: true };" : "Controlled refresh payload";
        byte[] manifestBytes;
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Update))
        {
            var manifestEntry = zip.GetEntry("manifest.json")!;
            JsonNode manifest;
            using (var stream = manifestEntry.Open()) manifest = JsonNode.Parse(stream)!;
            manifest["packageVersion"] = version; manifestBytes = JsonSerializer.SerializeToUtf8Bytes(manifest);
            manifestEntry.Delete();
            using (var stream = zip.CreateEntry("manifest.json").Open()) stream.Write(manifestBytes);
            zip.GetEntry(refreshedMember)?.Delete();
            using var writer = new StreamWriter(zip.CreateEntry(refreshedMember).Open()); writer.Write(refreshedContent);
        }
        entry["packageVersion"] = version;
        var updatedArchive = Path.Combine(bundle, entry["artifactName"]!.GetValue<string>() + "-" + version + ".zip");
        if (archive != updatedArchive) File.Move(archive, updatedArchive);
        archive = updatedArchive;
        entry["artifact"]!["url"] = new Uri(ExtensionCatalogFixture.Artifacts,
            entry["artifactName"]!.GetValue<string>() + "/" + Path.GetFileName(archive)).AbsoluteUri;
        entry["manifestSha256"] = Convert.ToHexStringLower(SHA256.HashData(manifestBytes));
        entry["artifact"]!["sha256"] = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(archive)));
        entry["artifact"]!["sizeBytes"] = new FileInfo(archive).Length;
        using var signer = new ExtensionCatalogFixture(useHostTestTrust: true);
        var signed = signer.Signed(2, channel, edit: value => value["entries"] = catalog["entries"]!.DeepClone());
        File.WriteAllBytes(Path.Combine(bundle, "index.json"), signed.Pointer);
        File.WriteAllBytes(Path.Combine(bundle, "catalog.json"), signed.Catalog);
        File.WriteAllBytes(Path.Combine(bundle, "catalog.sig.json"), signed.Signature);
        if (develop) await Assert.ThrowsAsync<IOException>(() => host.ReinstallBundleAsync());
        await host.ReinstallBundleAsync(develop);
        using var updatedClient = Client(host);
        using var updated = JsonDocument.Parse(await updatedClient.GetStringAsync("/control/v1/extensions"));
        Assert.Equal(revision + 1, Revision(updated, extensionId));
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(settings)!["saved"], JsonNode.Parse(await updatedClient.GetStringAsync("/control/v1/settings"))!["saved"]));
        if (!develop)
        {
            var updatedDates = Dates(updated, extensionId);
            Assert.Equal(originalDates.Created, updatedDates.Created);
            Assert.True(updatedDates.Updated > originalDates.Updated);
        }
        Assert.Equal(refreshedContent, File.ReadAllText(Path.Combine(host.Root, "runtime", "extensions", extensionId, refreshedMember)));
        await host.ReinstallBundleAsync(develop);
        using var replayClient = Client(host);
        using var replay = JsonDocument.Parse(await replayClient.GetStringAsync("/control/v1/extensions"));
        Assert.Equal(Revision(updated, extensionId), Revision(replay, extensionId));
        var catalogOnly = signer.Signed(3, channel, edit: value => value["entries"] = catalog["entries"]!.DeepClone());
        File.WriteAllBytes(Path.Combine(bundle, "index.json"), catalogOnly.Pointer);
        File.WriteAllBytes(Path.Combine(bundle, "catalog.json"), catalogOnly.Catalog);
        File.WriteAllBytes(Path.Combine(bundle, "catalog.sig.json"), catalogOnly.Signature);
        await host.ReinstallBundleAsync(develop);
        using var catalogClient = Client(host);
        using var refreshedCatalog = JsonDocument.Parse(await catalogClient.GetStringAsync("/control/v1/extensions/catalog/" + channel));
        Assert.Equal(3, refreshedCatalog.RootElement.GetProperty("identity").GetProperty("sequence").GetInt64());
        using var retained = JsonDocument.Parse(await catalogClient.GetStringAsync("/control/v1/extensions"));
        Assert.Equal(Revision(updated, extensionId), Revision(retained, extensionId));
        if (!develop) Assert.Equal(Dates(updated, extensionId), Dates(retained, extensionId));
        emulator?.VerifyUnchanged(); screenshot?.VerifyUnchanged();
    }

    [Fact]
    public async Task RejectsChangedInitialInput()
    {
        using var emulator = new BuiltExtensionInputs("emulator-support", "NEXUS_FORMAL_EMULATOR_PACKAGE_RECEIPT");
        using var screenshot = new BuiltExtensionInputs("live-screenshot", "NEXUS_PACKAGED_SCREENSHOT_RECEIPT");
        var host = new FrontendHostFixture();
        string? changedPath = null;
        byte[]? changedBytes = null;
        PhysicalObjectIdentity? changedIdentity = null;
        await using (host)
        {
            await Assert.ThrowsAsync<IOException>(() => host.StartAsync(emulator, additional: [screenshot], defaultBundle: true,
                changeInitial: directory =>
                {
                    changedPath = Directory.GetFiles(directory, "LiveScreenshot-*.zip").Single();
                    changedBytes = File.ReadAllBytes(changedPath);
                    changedBytes[0] ^= 1;
                    File.WriteAllBytes(changedPath, changedBytes);
                    changedIdentity = PhysicalObjectIdentity.Read(changedPath);
                }));
        }
        var errors = File.ReadAllLines(Path.Combine(host.Root, "frontend-host.stderr.log"));
        var failure = Assert.Single(errors, line => line.Contains("\"kind\":\"host.startup.failed\"", StringComparison.Ordinal));
        using var diagnostic = JsonDocument.Parse(failure);
        Assert.Equal("initial_extensions_package_changed", diagnostic.RootElement.GetProperty("reason").GetString());
        Assert.NotNull(changedPath);
        Assert.Equal(changedBytes, File.ReadAllBytes(changedPath));
        Assert.Equal(changedIdentity, PhysicalObjectIdentity.Read(changedPath));
        Assert.False(Directory.Exists(Path.Combine(host.Root, "runtime", "extensions", "emulator-support")));
        Assert.False(Directory.Exists(Path.Combine(host.Root, "runtime", "extensions", "live-screenshot")));
        Assert.True(Directory.Exists(Path.Combine(host.Root, "host", "package-info", "initial-extensions")));
        var state = Path.Combine(host.Root, "runtime", "state");
        using var database = DatabaseConnections.Open(Path.Combine(state, "nexus.db"), readOnly: true, allowPooling: true);
        using var query = database.CreateCommand();
        query.CommandText = "SELECT (SELECT count(*) FROM main.operations WHERE subject_id='host:initial-extensions' AND operation_kind='extension.apply') + (SELECT count(*) FROM main.extension_installations);";
        Assert.Equal(0L, query.ExecuteScalar());
    }

    [Fact]
    public async Task ReconcilesExternalDeletion()
    {
        using var emulator = new BuiltExtensionInputs("emulator-support", "NEXUS_FORMAL_EMULATOR_PACKAGE_RECEIPT");
        using var screenshot = new BuiltExtensionInputs("live-screenshot", "NEXUS_PACKAGED_SCREENSHOT_RECEIPT");
        await using var host = new FrontendHostFixture();
        await host.StartAsync(emulator, additional: [screenshot], defaultBundle: true);
        await host.ChangeStoppedAsync(root => Directory.Delete(Path.Combine(root, "extensions", "live-screenshot"), recursive: true));
        using var client = Client(host);
        using var state = JsonDocument.Parse(await client.GetStringAsync("/control/v1/extensions"));
        var removed = Assert.Single(state.RootElement.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("extensionId").GetString() == "live-screenshot");
        Assert.False(removed.GetProperty("isInstalled").GetBoolean());
        Assert.Equal(2, removed.GetProperty("installedRevision").GetInt64());
        Assert.Equal(JsonValueKind.Null, removed.GetProperty("unavailableReason").ValueKind);
        Assert.Equal(JsonValueKind.Null, removed.GetProperty("activationId").ValueKind);
        await host.ColdRestartAsync();
        using var restarted = Client(host);
        using var again = JsonDocument.Parse(await restarted.GetStringAsync("/control/v1/extensions"));
        var retained = Assert.Single(again.RootElement.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("extensionId").GetString() == "live-screenshot");
        Assert.True(JsonElement.DeepEquals(removed, retained));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreservesDamagedInstallation(bool parentChanged)
    {
        using var emulator = new BuiltExtensionInputs("emulator-support", "NEXUS_FORMAL_EMULATOR_PACKAGE_RECEIPT");
        using var screenshot = new BuiltExtensionInputs("live-screenshot", "NEXUS_PACKAGED_SCREENSHOT_RECEIPT");
        await using var host = new FrontendHostFixture();
        await host.StartAsync(emulator, additional: [screenshot], defaultBundle: true);
        var scanner = new FileTreeScanner(SnapshotBudget.Default);
        string? heldExtensions = null;
        FileTreeSnapshot? heldTree = null;
        IReadOnlyList<PhysicalTreeObject>? heldObjects = null;
        await host.ChangeStoppedAsync(root =>
        {
            if (parentChanged)
            {
                var original = Path.Combine(root, "extensions");
                heldExtensions = Path.Combine(root, "held-extensions");
                var originalIdentity = PhysicalObjectIdentity.Read(original);
                var wait = Stopwatch.StartNew();
                while (true)
                {
                    try { Directory.Move(original, heldExtensions); break; }
                    catch (IOException error) when (error.HResult == unchecked((int)0x80070020) && wait.Elapsed < TimeSpan.FromSeconds(3))
                    { Thread.Sleep(25); }
                }
                Assert.Equal(originalIdentity, PhysicalObjectIdentity.Read(heldExtensions));
                heldTree = scanner.Capture(heldExtensions, default);
                heldObjects = PhysicalTreeIdentity.Capture(heldExtensions, heldTree);
                Directory.CreateDirectory(original);
                Assert.NotEqual(originalIdentity, PhysicalObjectIdentity.Read(original));
            }
            else File.Delete(Path.Combine(root, "extensions", "live-screenshot", "manifest.json"));
        });
        using var client = Client(host);
        using var state = JsonDocument.Parse(await client.GetStringAsync("/control/v1/extensions"));
        var broken = Assert.Single(state.RootElement.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("extensionId").GetString() == "live-screenshot");
        Assert.True(broken.GetProperty("isInstalled").GetBoolean());
        Assert.Equal(1, broken.GetProperty("installedRevision").GetInt64());
        Assert.Equal(parentChanged ? "extension_directory_unavailable" : "extension_files_changed",
            broken.GetProperty("unavailableReason").GetString());
        Assert.Equal(JsonValueKind.Null, broken.GetProperty("activationId").ValueKind);
        if (parentChanged)
        {
            Assert.NotNull(heldExtensions);
            Assert.NotNull(heldTree);
            Assert.NotNull(heldObjects);
            var retained = scanner.Capture(heldExtensions, default);
            Assert.Equal(FileObjectKind.Directory, retained.Shape);
            Assert.Contains(heldTree.Entries, entry => entry.RelativePath == "live-screenshot/manifest.json");
            Assert.True(heldTree.Entries.SequenceEqual(retained.Entries));
            Assert.Equal(heldObjects, PhysicalTreeIdentity.Capture(heldExtensions, retained));
        }
        if (!parentChanged)
        {
            using var settings = JsonDocument.Parse(await client.GetStringAsync("/control/v1/settings"));
            var operation = Guid.NewGuid();
            using var accepted = await client.PostAsJsonAsync("/control/v1/extensions/apply", new
            {
                format = "nexus.control.extension-apply", version = 1, operationId = operation,
                command = new { action = "remove", extensionId = "live-screenshot", expectedInstalledRevision = 1,
                    expectedSettingsRevision = settings.RootElement.GetProperty("saved").GetProperty("revision").GetInt64(),
                    catalog = (object?)null, candidate = (object?)null }
            });
            Assert.True(accepted.IsSuccessStatusCode, await accepted.Content.ReadAsStringAsync());
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            while (true)
            {
                using var result = JsonDocument.Parse(await client.GetStringAsync("/control/v1/extensions/operations/" + operation, deadline.Token));
                if (result.RootElement.GetProperty("outcome").GetString() == "removed") break;
                await Task.Delay(50, deadline.Token);
            }
            Assert.False(Directory.Exists(Path.Combine(host.Root, "runtime", "extensions", "live-screenshot")));
        }
        emulator.VerifyUnchanged();
        screenshot.VerifyUnchanged();
    }

    [Theory]
    [InlineData("applied")]
    [InlineData("committed")]
    public async Task RecoversInitialInputsOffline(string point)
    {
        using var emulator = new BuiltExtensionInputs("emulator-support", "NEXUS_FORMAL_EMULATOR_PACKAGE_RECEIPT");
        using var screenshot = new BuiltExtensionInputs("live-screenshot", "NEXUS_PACKAGED_SCREENSHOT_RECEIPT");
        using var catalog = new ExtensionCatalogFixture(useHostTestTrust: true);
        var instance = catalog.Instance;
        var root = Path.GetDirectoryName(instance.RuntimeRoot)!;
        var source = Path.Combine(root, "initial-inputs");
        using (var packages = new FrontendPackages(catalog, [emulator, screenshot]))
        { packages.Publish(); packages.WriteDefaults(source); }
        var host = Path.Combine(root, "host"); Directory.CreateDirectory(host);
        var input = Path.Combine(root, "initial-crash.json"); var report = Path.Combine(root, "initial-barrier.json");
        File.WriteAllBytes(input, JsonSerializer.SerializeToUtf8Bytes(new { Instance = instance, Source = source, HostRoot = host, Report = report, Point = point }));
        catalog.Lease.Dispose();
        using var owner = new OwnedCrashProcess();
        var writer = owner.Start(["initial-extensions-recovery", input], root, instance.InstanceId, Guid.NewGuid(), Path.Combine(root, "native.json"));
        var barrier = await owner.ReadReportAsync(report, TimeSpan.FromSeconds(60));
        Assert.Equal(instance, barrier.GetProperty("Instance").Deserialize<RuntimeInstance>());
        Assert.Equal(writer.ProcessId, barrier.GetProperty("processId").GetInt32());
        Assert.Equal(point, barrier.GetProperty("requestedPoint").GetString());
        var applied = point == "applied";
        Assert.Equal(applied ? JournalPhase.Applied : JournalPhase.Committed, (JournalPhase)barrier.GetProperty("phase").GetInt32());
        Assert.Equal(applied ? "SqlProjectionCommitted" : "JournalFlushed", barrier.GetProperty("persistencePoint").GetString());
        Assert.NotEqual(Guid.Empty, barrier.GetProperty("journalId").GetGuid());
        var stopped = await owner.StopAsync();
        Assert.True(stopped.CompleteJobStopped);
        Assert.Equal(writer, stopped.Identity);
        Assert.False(File.Exists(input + ".failure.json"));
        Directory.Delete(source, recursive: true);
        using var lease = InstanceLease.Acquire(instance, new());
        var roots = new PayloadApplyRoots(host, Path.Combine(instance.RuntimeRoot, "extensions"));
        var database = NexusStateDatabase.OpenExisting(instance, Path.Combine(root, "inspection"),
            new JournalStartupAdmission(instance, new(), roots, null, null), lease);
        var recovery = new StartupJournalRecovery(instance, new(), database, roots, null).Recover(lease);
        var resources = new ResourceLeaseManager(new HostLifecycle(recovery, TimeProvider.System));
        await using var runtime = new ExtensionRuntimeLifecycle(instance, database, lease, new(), roots, resources,
            recovery, new(), ExtensionReleaseTrust.Configured());
        var initializer = new InitialExtensionInstaller(instance, database, lease, new(), roots, resources, recovery, runtime, null);
        await initializer.InitializeAsync(source, default);
        var installed = runtime.ReadStates();
        Assert.Equal(new[] { "emulator-support", "live-screenshot" }, installed.Select(item => item.ExtensionId).Order(StringComparer.Ordinal));
        Assert.All(installed, item => { Assert.True(item.IsInstalled); Assert.True(item.DesiredEnabled); });
        await initializer.InitializeAsync(source, default);
        Assert.Equal(installed.Select(item => (item.ExtensionId, item.InstalledRevision, item.IsInstalled, item.DesiredEnabled)),
            runtime.ReadStates().Select(item => (item.ExtensionId, item.InstalledRevision, item.IsInstalled, item.DesiredEnabled)));
        Assert.False(Directory.Exists(source));
        Assert.True(new InitialExtensionStateStore(instance, database, lease).Read()?.Complete);
    }

    private static long Revision(JsonDocument state, string extensionId) => state.RootElement.GetProperty("items").EnumerateArray()
        .Single(item => item.GetProperty("extensionId").GetString() == extensionId).GetProperty("installedRevision").GetInt64();

    private static (DateTimeOffset Created, DateTimeOffset Updated) Dates(JsonDocument state, string extensionId)
    {
        var metadata = state.RootElement.GetProperty("items").EnumerateArray()
            .Single(item => item.GetProperty("extensionId").GetString() == extensionId).GetProperty("metadata");
        return (metadata.GetProperty("createdAt").GetDateTimeOffset(), metadata.GetProperty("updatedAt").GetDateTimeOffset());
    }

    private static HttpClient Client(FrontendHostFixture host)
    {
        var client = new HttpClient { BaseAddress = host.Address, Timeout = TimeSpan.FromSeconds(45) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", host.Token);
        return client;
    }
}
