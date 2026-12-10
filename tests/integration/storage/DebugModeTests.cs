using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed partial class DebugModeTests
{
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
    public async Task PreservesRealArchiveWhenVerifiedRestoreHasLostACredential()
    {
        var instance = NewInstance();
        var coordinator = Enable(instance);
        SecretFieldStatus credential;
        using (var lease = InstanceLease.Acquire(instance, new()))
        {
            var database = RuntimeStorage.Initialize(instance, lease);
            using var value = new SecretValue("restore-fixture");
            var fields = new SecretFieldStore(instance, database, null);
            credential = await fields.ApplyAsync(Guid.NewGuid(), new("fixture-extension", Guid.NewGuid(), "credential"), 0,
                SecretDisposition.Set, value, default);
        }
        var initial = Start(instance, coordinator);
        _ = coordinator.Request(initial, DebugProfile.Empty, 600, DebugSeedMode.Fixed, Guid.NewGuid());
        var empty = Start(instance, coordinator);
        _ = coordinator.Request(empty, DebugProfile.Off, 600, DebugSeedMode.Fixed, Guid.NewGuid());
        var restoring = 0;
        var interruption = new DebugRuntimeCoordinator(instance, phase =>
        {
            if (phase == DebugStoragePhase.Restoring && ++restoring == 2)
                throw new OperationCanceledException("restore verification persisted");
        });
        Assert.Throws<OperationCanceledException>(() => Start(instance, interruption));
        var name = $"{credential.SecretId!.Value:D}.dpapi";
        var backup = Path.Combine(instance.RuntimeRoot, "debug-backup", "real", "secrets", name);
        var restored = Path.Combine(instance.RuntimeRoot, "secrets", name);
        Assert.Equal(File.ReadAllBytes(backup), File.ReadAllBytes(restored));
        var original = File.ReadAllBytes(backup);
        File.Delete(restored);

        Assert.ThrowsAny<IOException>(() => Start(instance, coordinator));

        Assert.Equal(original, File.ReadAllBytes(backup));
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("cleared")]
    [InlineData("configured")]
    public async Task IssuesOnlyTheArchivedBearerAndRestoresTheOriginalCredential(string original)
    {
        const string realToken = "real-test-token";
        const string simulatedToken = "simulation-test-token";
        var instance = NewInstance();
        var coordinator = Enable(instance);
        var key = SecretFieldKey.HostControlBearer(instance.InstanceId);
        var proxy = SecretFieldKey.HostProxyPassword(instance.InstanceId);
        SecretFieldStatus saved;
        using (var lease = InstanceLease.Acquire(instance, new()))
        {
            var database = RuntimeStorage.Initialize(instance, lease);
            var store = new SecretFieldStore(instance, database, null);
            using var value = new SecretValue(realToken);
            if (original != "absent")
                await store.ApplyAsync(Guid.NewGuid(), key, 0, SecretDisposition.Set, value, default);
            if (original == "cleared")
                await store.ApplyAsync(Guid.NewGuid(), key, 1, SecretDisposition.Clear, null, default);
            saved = await store.GetStateAsync(key, default);
            await store.ApplyAsync(Guid.NewGuid(), proxy, 0, SecretDisposition.Set, value, default);
        }

        var off = Start(instance, coordinator);
        _ = coordinator.Request(off, DebugProfile.Empty, 600, DebugSeedMode.Fixed, Guid.NewGuid());
        var empty = Start(instance, coordinator);
        await VerifyGeneration(false, SecretDisposition.Set);
        _ = coordinator.Request(empty, DebugProfile.Light, 600, DebugSeedMode.Fixed, Guid.NewGuid());
        var light = Start(instance, coordinator);
        await VerifyGeneration(false, SecretDisposition.Clear);
        _ = coordinator.Request(light, DebugProfile.Off, 600, DebugSeedMode.Fixed, Guid.NewGuid());
        Assert.Equal(DebugProfile.Off, Start(instance, coordinator).ActiveProfile);
        await VerifyGeneration(true, null);

        async Task VerifyGeneration(bool restored, SecretDisposition? change)
        {
            using var lease = InstanceLease.Acquire(instance, new());
            var database = RuntimeStorage.Initialize(instance, lease);
            var recovery = new RecoveryIndex();
            recovery.PublishVerified(0, 1, []);
            var resources = new ResourceLeaseManager(new(recovery, TimeProvider.System));
            var service = new SecretFieldService(instance, database, lease, resources, recovery, new());
            using var verifier = new ControlBearerVerifier(instance, database, lease, recovery, service);
            var issued = await service.GetStateAsync(key, default);
            Assert.Equal(saved.IsConfigured, verifier.Verify(realToken) is not null);
            Assert.Null(verifier.Verify(simulatedToken));
            Assert.Equal(restored, (await service.GetStateAsync(proxy, default)).IsConfigured);
            if (restored) Assert.Equal(saved, issued);
            else
            {
                Assert.Equal(saved.IsConfigured ? 1 : 0, issued.Revision);
                if (saved.IsConfigured) Assert.NotEqual(saved.SecretId, issued.SecretId);
            }
            if (change is { } disposition)
            {
                using var value = new SecretValue(simulatedToken);
                await service.ApplyAsync(Guid.NewGuid(), key, issued.Revision, disposition,
                    disposition == SecretDisposition.Set ? value : null, default);
                Assert.Null(verifier.Verify(realToken));
                Assert.Equal(disposition == SecretDisposition.Set, verifier.Verify(simulatedToken) is not null);
            }
        }
    }

    [Fact]
    public async Task KeepsRemoteServiceSettingsInSimulationWithoutAServiceRestartReason()
    {
        var instance = NewInstance();
        var coordinator = Enable(instance);
        var settings = HostSettings.Default with { Service = HostSettings.Default.Service with { AllowRemoteAccess = true } };
        File.WriteAllBytes(Path.Combine(new RuntimeLayout(instance).Config, "settings.json"), HostSettingsDocument.Encode(settings, true));
        var initial = Start(instance, coordinator);
        _ = coordinator.Request(initial, DebugProfile.Empty, 600, DebugSeedMode.Fixed, Guid.NewGuid());

        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = new HttpClient { BaseAddress = address, Timeout = TimeSpan.FromSeconds(5) };
            using var snapshot = await Json(client, "/control/v1/settings");
            var response = snapshot.RootElement;
            var savedService = response.GetProperty("saved").GetProperty("values").GetProperty("service");
            var effectiveService = response.GetProperty("effective").GetProperty("service");
            Assert.True(savedService.GetProperty("allowRemoteAccess").GetBoolean());
            Assert.Equal(savedService.GetRawText(), effectiveService.GetRawText());
            Assert.Empty(response.GetProperty("restartReasons").EnumerateArray());
            foreach (var path in new[] { "/emulators", "/plugin/example/settings" })
            {
                using var shell = await client.GetAsync(path);
                shell.EnsureSuccessStatusCode();
                Assert.Equal("text/html", shell.Content.Headers.ContentType?.MediaType);
            }
        });
    }

    private static JsonDocument ParseLogEvent(string? line, string kind)
    {
        Assert.StartsWith("data: ", line);
        var document = JsonDocument.Parse(line![6..]);
        Assert.Equal(kind, document.RootElement.GetProperty("kind").GetString());
        return document;
    }

    [Fact]
    public async Task SwitchesProfilesInTheSameProcessAtTheSamePort()
    {
        var instance = NewInstance();
        _ = Enable(instance);
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = new HttpClient { BaseAddress = address, Timeout = TimeSpan.FromSeconds(5) };
            using var initial = await Json(client, "/control/v1/status");
            var originalPid = initial.RootElement.GetProperty("processId").GetInt32();
            await Switch(client, instance, originalPid, "empty");
            using (var state = await Json(client, "/control/v1/debug/state"))
                Assert.Equal("empty", state.RootElement.GetProperty("activeProfile").GetString());
#if NEXUS_FAST_BUILD
            using (var plugins = await Json(client, "/control/v1/extensions"))
            {
                var items = plugins.RootElement.GetProperty("items").EnumerateArray().ToArray();
                Assert.Equal(new[] { "baah", "bettergi", "custom-wallpaper", "emulator-support", "game-activities",
                    "game-checkin", "maa-framework", "maaend", "maas", "march7th", "oknte", "okww", "zzzonedragon" },
                    items.Select(item => item.GetProperty("extensionId").GetString()).Order(StringComparer.Ordinal));
                Assert.Equal(new[] { "custom-wallpaper", "game-activities", "game-checkin", "maa-framework" }, items
                    .Where(item => item.TryGetProperty("activationId", out var activation) && activation.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetProperty("extensionId").GetString()).Order());
            }
#endif
            await Switch(client, instance, originalPid, "empty", seedMode: "random");
            using (var state = await Json(client, "/control/v1/debug/state"))
                Assert.Equal("random", state.RootElement.GetProperty("seedMode").GetString());
            await Switch(client, instance, originalPid, "empty", seedMode: "random", regenerate: true);
            await Switch(client, instance, originalPid, "heavy");
            using (var unchanged = await client.PostAsJsonAsync("/control/v1/debug/profile", new
                { profile = "heavy", historyScale = 600, seedMode = "fixed", regenerate = false }))
            {
                Assert.Equal(HttpStatusCode.Conflict, unchanged.StatusCode);
                using var rejection = JsonDocument.Parse(await unchanged.Content.ReadAsStringAsync());
                Assert.Equal("debug_profile_unchanged", rejection.RootElement.GetProperty("code").GetString());
            }
            await Switch(client, instance, originalPid, "heavy", historyScale: 2000);
            using (var state = await Json(client, "/control/v1/debug/state"))
                Assert.Equal(2000, state.RootElement.GetProperty("historyScale").GetInt32());
            await Switch(client, instance, originalPid, "off");
            using (var state = await Json(client, "/control/v1/debug/state"))
                Assert.Equal("off", state.RootElement.GetProperty("activeProfile").GetString());
            Assert.False(File.Exists(Path.Combine(instance.RuntimeRoot, "debug-backup", "state.json")));
        });
    }

    [Fact]
    public async Task AcceptsDebugSwitchAfterAnInFlightPluginReferenceReleases()
    {
        var instance = NewInstance();
        var coordinator = Enable(instance);
        using var lease = InstanceLease.Acquire(instance, new());
        var session = coordinator.PrepareBeforeStartup(lease, installing: false);
        var database = RuntimeStorage.Initialize(instance, lease);
        var recovery = new RecoveryIndex();
        recovery.PublishVerified(0, 1, []);
        var lifecycle = new HostLifecycle(recovery, TimeProvider.System);
        var resources = new ResourceLeaseManager(lifecycle);
        using var reference = resources.TryAcquire(Guid.NewGuid(), [new("extension:sample", ResourceClaimMode.Reference)]).Lease;
        Assert.NotNull(reference);
        using var host = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder().Build();
        using var config = new RuntimeConfigStore(instance, false, null);
        var restart = new DebugColdRestart(coordinator, session, lease, config, database, lifecycle, resources,
            host.Services.GetRequiredService<IHostApplicationLifetime>(), new(null, null, null), 12345,
            new(() => new AutomationDefinitionStore(database).Read(), null), null);

        var pending = restart.AcceptAsync(new DefaultHttpContext().Response, DebugProfile.Light, 600, DebugSeedMode.Fixed, false);
        Assert.Equal(HostLifecyclePhase.Draining, lifecycle.Phase);
        Assert.False(pending.IsCompleted);
        reference.Dispose();
        var accepted = await pending.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(DebugProfile.Light, accepted.TargetProfile);
        Assert.Equal(HostLifecyclePhase.ClosePermitted, lifecycle.Phase);
    }

    private static async Task Switch(HttpClient client, RuntimeInstance instance, int processId, string profile,
        int historyScale = 600, string seedMode = "fixed", bool regenerate = false, bool allowBusy = true)
    {
        using var admission = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var request = new { profile, historyScale, seedMode, regenerate };
        Guid operationId;
        while (true)
        {
            using var response = await client.PostAsJsonAsync("/control/v1/debug/profile", request, admission.Token);
            var body = await response.Content.ReadAsStringAsync(admission.Token);
            using var reply = JsonDocument.Parse(body);
            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                operationId = reply.RootElement.GetProperty("operationId").GetGuid();
                Assert.NotEqual(Guid.Empty, operationId);
                Assert.Equal(instance.InstanceId, reply.RootElement.GetProperty("instanceId").GetGuid());
                Assert.Equal(profile, reply.RootElement.GetProperty("targetProfile").GetString());
                break;
            }
            Assert.True(allowBusy && response.StatusCode == HttpStatusCode.Conflict &&
                reply.RootElement.GetProperty("code").GetString() == "debug_switch_busy", $"{response.StatusCode}: {body}");
            await Task.Delay(TimeSpan.FromMilliseconds(250), admission.Token);
        }
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        using var host = Process.GetProcessById(processId);
        while (!deadline.IsCancellationRequested)
        {
            try
            {
                using var state = await Json(client, "/control/v1/debug/state");
                var value = state.RootElement;
                if (value.GetProperty("generation").ValueKind == JsonValueKind.String &&
                    value.GetProperty("operationId").ValueKind == JsonValueKind.String &&
                    value.GetProperty("operationId").GetGuid() == operationId)
                {
                    Assert.Equal(profile, value.GetProperty("activeProfile").GetString());
                    using var snapshot = await Json(client, "/control/v1/status");
                    Assert.Equal(processId, snapshot.RootElement.GetProperty("processId").GetInt32());
                    return;
                }
            }
            catch (HttpRequestException) when (!host.HasExited && !deadline.IsCancellationRequested)
            { await Task.Delay(TimeSpan.FromMilliseconds(250), deadline.Token); continue; }
            await Task.Delay(TimeSpan.FromMilliseconds(250), deadline.Token);
        }
        throw new IOException("test_debug_successor_not_ready");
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
