using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Scheduling;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

public sealed partial class DebugModeTests
{
    private const string Execution = "/control/v1/execution";
    private const string Previews = "/control/v1/media/previews";
    private const string Operations = "/control/v1/operations";

    [Fact]
    public async Task SimulatesSharedSelectionAndPersistsOperationsWithTheirOriginalOwner()
    {
        var instance = NewInstance();
        _ = Enable(instance);
        await EnablePluginTestRemoteAccess(instance);
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var local = ExecutionClient(address);
            using var remote = ExecutionClient(new($"http://{RemoteAddress()}:{address.Port}"));
            remote.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", RemoteToken);
            var pid = await ExecutionHostPid(local);
            await Switch(local, instance, pid, "light");
            using (await PostPlugin(local, "/control/v1/debug/running", new { executionSpeed = "realistic", executionOutcome = "succeed" })) { }
            var fixture = await ExecutionFixture(local);
            var blocked = Selection(fixture, new { kind = "script", scriptId = fixture.Scripts[4] });
            await AssertPreview(local, blocked, false, "execution_extension_disabled");
            await SetPluginPreference(local, "debug-plugin-disabled", true);
            await AssertPluginError(local, Execution + "/start/" + Guid.NewGuid(), blocked, HttpStatusCode.Conflict, "revision_conflict");
            await AssertPluginError(local, Execution + "/preview", blocked, HttpStatusCode.Conflict, "revision_conflict");
            fixture = await ExecutionFixture(local);
            await AssertPreview(local, Selection(fixture, new { kind = "script", scriptId = fixture.Scripts[4] }), true);
            await AssertPreview(local, Selection(fixture, new { kind = "script", scriptId = fixture.Scripts[6] }), false, "configuration_required");
            await AssertPreview(local, Selection(fixture, new { kind = "binding", bindingId = fixture.CappedBinding }), false, "execution_daily_success_limit");
            await AssertPreview(local, Selection(fixture, new { kind = "binding", bindingId = fixture.DisabledBinding }), false, "execution_binding_disabled");

            object[] targets = [new { kind = "script", scriptId = fixture.Scripts[0] }, new { kind = "queue", queueId = fixture.Queue },
                new { kind = "binding", bindingId = fixture.Binding }, new { kind = "scriptUser", scriptId = fixture.Scripts[0], userId = fixture.User },
                new { kind = "projectInitialization", bindingId = fixture.Binding }];
            foreach (var target in targets)
            {
                var selection = Selection(fixture, target);
                await AssertPreview(local, selection, true);
                var operation = Guid.NewGuid();
                using (var response = await local.PostAsJsonAsync(Execution + "/start/" + operation, selection))
                    Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
                using var receipt = await Json(local, $"{Operations}/{operation}");
                var run = receipt.RootElement.GetProperty("runId").GetGuid();
                var attempt = receipt.RootElement.GetProperty("attemptId").GetGuid();
                Assert.Equal("execution.start", receipt.RootElement.GetProperty("kind").GetString());
                Assert.Equal("accepted", receipt.RootElement.GetProperty("status").GetString());
                Assert.NotEqual(Guid.Empty, receipt.RootElement.GetProperty("initialJournalId").GetGuid());
                await AssertMissing(remote, $"{Operations}/{operation}");
                using var replay = await PostExecution(local, Execution + "/start/" + operation, selection);
                Assert.Equal(run, replay.RootElement.GetProperty("runId").GetGuid());
                Assert.Equal(attempt, replay.RootElement.GetProperty("attemptId").GetGuid());
                Assert.False(replay.RootElement.GetProperty("acceptance").GetProperty("isNew").GetBoolean());
                await AssertPluginError(local, Execution + "/start/" + operation,
                    Selection(fixture, new { kind = "script", scriptId = fixture.Scripts[4] }), HttpStatusCode.Conflict, "operation_conflict");
                await CancelExecution(local, operation, run, attempt, "execution.cancel");
                await WaitForState(local, $"{Operations}/{operation}", item => item.GetProperty("status").GetString() == "completed");
                using var completedReplay = await PostExecution(local, Execution + "/start/" + operation, selection);
                Assert.Equal(attempt, completedReplay.RootElement.GetProperty("attemptId").GetGuid());
                Assert.Equal("completed", completedReplay.RootElement.GetProperty("acceptance").GetProperty("status").GetString());
            }
            await SetPluginPreference(local, "debug-plugin-community", false);
            fixture = await ExecutionFixture(local);
            await AssertPreview(local, Selection(fixture, new { kind = "queue", queueId = fixture.DependencyQueue }), true,
                "execution_queue_dependency_not_successful");
        });
    }

    [Fact]
    public async Task SimulatedLogsFramesAndArchivesUseTheSameRunAndAttempt()
    {
        var instance = NewInstance();
        _ = Enable(instance);
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = ExecutionClient(address);
            var pid = await ExecutionHostPid(client);
            await Switch(client, instance, pid, "light");
            using (await PostPlugin(client, "/control/v1/debug/running", new { executionSpeed = "fast", executionOutcome = "succeed" })) { }
            var fixture = await ExecutionFixture(client);
            var selection = Selection(fixture, new { kind = "binding", bindingId = fixture.Binding });
            var before = await PreviewSuccessCount(client, selection);
            var (operation, run, attempt) = await StartExecution(client, selection);
            using (var active = await Json(client, Execution + "/active"))
            {
                var item = Assert.Single(active.RootElement.GetProperty("items").EnumerateArray(), item => item.GetProperty("runId").GetGuid() == run);
                Assert.Equal(run, item.GetProperty("runId").GetGuid());
                Assert.Equal(attempt, item.GetProperty("attemptId").GetGuid());
                Assert.Equal("manual", item.GetProperty("display").GetProperty("mode").GetString());
                Assert.True(item.GetProperty("canCancel").GetBoolean());
            }
            var logPath = $"{Execution}/runs/{run}/attempts/{attempt}/logs/step-1";
            var events = AssertLogFrames(client, logPath + "/main/events", "main");
            var preEvents = AssertLogFrames(client, logPath + "/preHook/events", "preHook");
            var postEvents = AssertLogFrames(client, logPath + "/postHook/events", "postHook");
            using var open = await PostPlugin(client, Previews, MediaGrant(run, attempt));
            var preview = $"{Previews}/{open.RootElement.GetProperty("previewId").GetGuid()}";
            var first = await ReadFrame(client, preview);
            var next = await ReadFrame(client, preview);
            Assert.NotEqual(first.Digest, next.Digest);
            Assert.True(next.At > first.At);
            using (var closed = await client.PostAsync(preview + "/close", null)) closed.EnsureSuccessStatusCode();
            using (var gone = await client.GetAsync(preview + "/frame")) Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
            await Task.WhenAll(events, preEvents, postEvents);
            await WaitForState(client, $"{Operations}/{operation}", item => item.GetProperty("status").GetString() == "completed");

            var archived = $"/control/v1/records/{run}/attempts/{attempt}";
            using var report = await Json(client, archived + "/report");
            Assert.Equal(operation, report.RootElement.GetProperty("operationId").GetGuid());
            Assert.Equal(attempt, report.RootElement.GetProperty("attemptId").GetGuid());
            Assert.All(report.RootElement.GetProperty("steps").EnumerateArray(), step =>
                Assert.Contains(step.GetProperty("phase").GetString(), new[] { "restored", "skipped" }));
            Assert.Equal(before + 1, await PreviewSuccessCount(client, selection));
            using var logs = await Json(client, archived + "/logs");
            Assert.Equal(3, logs.RootElement.GetProperty("items").GetArrayLength());
            using var post = await Json(client, archived + "/logs/step-1/postHook/tail");
            Assert.NotEmpty(post.RootElement.GetProperty("slices").EnumerateArray());
            await AssertClosedLogTail(client, logPath + "/postHook/events", "postHook");
            using var images = await Json(client, archived + "/images");
            var image = Assert.Single(images.RootElement.GetProperty("items").EnumerateArray());
            var key = image.GetProperty("key");
            Assert.Equal(run, key.GetProperty("runId").GetGuid());
            Assert.Equal(attempt, key.GetProperty("attemptId").GetGuid());
            using var original = await client.GetAsync(archived + $"/images/step-1/{key.GetProperty("captureId").GetGuid()}/original?resultSha256={image.GetProperty("resultSha256").GetString()}");
            original.EnsureSuccessStatusCode();
            Assert.Equal("image/png", original.Content.Headers.ContentType?.MediaType);
        });
    }

    [Fact]
    public async Task CancelsWaitingRetriesAndDrainsActiveWritersAcrossDebugProfiles()
    {
        var instance = NewInstance();
        _ = Enable(instance);
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = ExecutionClient(address);
            var pid = await ExecutionHostPid(client);
            await Switch(client, instance, pid, "light");
            using (await PostPlugin(client, "/control/v1/debug/running", new { executionSpeed = "fast", executionOutcome = "retry" })) { }
            var fixture = await ExecutionFixture(client);
            var selection = Selection(fixture, new { kind = "binding", bindingId = fixture.Binding });
            var (operation, run, attempt) = await StartExecution(client, selection);
            await WaitForState(client, Execution + "/active", root => root.GetProperty("items").EnumerateArray().Any(item =>
                item.GetProperty("attemptId").GetGuid() == attempt && item.GetProperty("phase").GetString() == "retryWaiting"));
            await CancelExecution(client, operation, run, attempt, "execution.retry.cancel");
            await WaitForState(client, $"{Operations}/{operation}", item => item.GetProperty("status").GetString() == "completed");
            await AssertArchivedTimeout(client, instance, run, attempt);

            using (await PostPlugin(client, "/control/v1/debug/running", new { executionSpeed = "instant", executionOutcome = "retry" })) { }
            var initialization = await StartExecution(client, Selection(fixture,
                new { kind = "projectInitialization", bindingId = fixture.Binding }));
            await WaitForState(client, $"{Operations}/{initialization.Operation}", item => item.GetProperty("status").GetString() == "completed");
            await AssertArchivedTimeout(client, instance, initialization.Run, initialization.Attempt);

            var retry = await StartExecution(client, selection);
            await WaitForState(client, $"{Operations}/{retry.Operation}", item => item.GetProperty("status").GetString() == "completed");
            using (var history = await Json(client, $"/control/v1/records/{retry.Run}/attempts"))
                Assert.Equal(2, history.RootElement.GetProperty("items").GetArrayLength());

            foreach (var target in new[] { "heavy", "off" })
            {
                using (await PostPlugin(client, "/control/v1/debug/running", new { executionSpeed = "realistic", executionOutcome = "succeed" })) { }
                fixture = await ExecutionFixture(client);
                if (target == "off")
                    foreach (var script in new[] { 7, 8, 10 })
                        await AssertPreview(client, Selection(fixture, new { kind = "script", scriptId = fixture.Scripts[script] }), false,
                            "execution_extension_provider_unavailable");
                var active = await StartExecution(client, Selection(fixture, new { kind = "binding", bindingId = fixture.Binding }));
                using var open = await PostPlugin(client, Previews, MediaGrant(active.Run, active.Attempt));
                var preview = $"{Previews}/{open.RootElement.GetProperty("previewId").GetGuid()}";
                using var log = await client.GetAsync($"{Execution}/runs/{active.Run}/attempts/{active.Attempt}/logs/step-1/main/events",
                    HttpCompletionOption.ResponseHeadersRead);
                log.EnsureSuccessStatusCode();
                await Switch(client, instance, pid, target, allowBusy: false);
                _ = await log.Content.ReadAsStringAsync().WaitAsync(TimeSpan.FromSeconds(8));
                await AssertMissing(client, preview + "/frame");
                await AssertMissing(client, $"{Operations}/{active.Operation}");
            }
        });
    }

    private static async Task AssertArchivedTimeout(HttpClient client, RuntimeInstance instance, Guid run, Guid attempt)
    {
        using var history = await Json(client, $"/control/v1/records/{run}/attempts");
        Assert.Single(history.RootElement.GetProperty("items").EnumerateArray());
        using var report = await Json(client, $"/control/v1/records/{run}/attempts/{attempt}/report");
        Assert.False(report.RootElement.GetProperty("cancellationRequested").GetBoolean());
        using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
        using var receipt = DatabaseConnections.Command(connection, null,
            "SELECT reason_code FROM attempt_receipts WHERE attempt_id=$0;", attempt.ToString("D"));
        Assert.Equal("execution_step_stall_timeout", receipt.ExecuteScalar());
    }

    [Fact]
    public async Task ReportsArchiveFailureOnTheOperationAndAllowsProfileSwitch()
    {
        var instance = NewInstance();
        _ = Enable(instance);
        await RuntimeStorageTests.WithHost(instance.RuntimeRoot, async address =>
        {
            using var client = ExecutionClient(address);
            var pid = await ExecutionHostPid(client);
            await Switch(client, instance, pid, "light");
            using (await PostPlugin(client, "/control/v1/debug/running", new { executionSpeed = "realistic", executionOutcome = "succeed" })) { }
            var fixture = await ExecutionFixture(client);
            var selection = Selection(fixture, new { kind = "binding", bindingId = fixture.Binding });
            var (operation, run, attempt) = await StartExecution(client, selection);
            var suffix = run.ToString("N")[..8];
            var directory = Assert.Single(Directory.EnumerateDirectories(new RuntimeLayout(instance).RunLogs, "*" + suffix,
                SearchOption.AllDirectories));
            File.WriteAllText(Path.Combine(directory, "run.json"), "{}");
            await CancelExecution(client, operation, run, attempt, "execution.cancel");
            await WaitForState(client, $"{Operations}/{operation}", item => item.GetProperty("status").GetString() != "accepted");
            using (var failed = await Json(client, $"{Operations}/{operation}"))
            {
                Assert.Equal("failed", failed.RootElement.GetProperty("status").GetString());
                Assert.Equal("debug_execution_archive_failed", failed.RootElement.GetProperty("reasonCode").GetString());
                Assert.Equal(run, failed.RootElement.GetProperty("runId").GetGuid());
            }
            using (var replay = await PostExecution(client, $"{Execution}/start/{operation}", selection))
                Assert.Equal("failed", replay.RootElement.GetProperty("acceptance").GetProperty("status").GetString());
            await Switch(client, instance, pid, "off", allowBusy: false);
        });
    }

    [Fact]
    public async Task AdmitsScheduledSimulationUnderTheSchedulerIdentity()
    {
        var instance = NewInstance();
        var coordinator = Enable(instance);
        _ = coordinator.Request(Start(instance, coordinator), DebugProfile.Light, 600, DebugSeedMode.Fixed, Guid.NewGuid());
        using var lease = InstanceLease.Acquire(instance, new());
        var session = coordinator.PrepareBeforeStartup(lease, installing: false);
        lease.BindDebugSession(session);
        var database = RuntimeStorage.Initialize(instance, lease);
        var roots = new PayloadApplyRoots(PhysicalPathPolicy.RuntimeApplicationDirectory(), Path.Combine(instance.RuntimeRoot, "extensions"));
        var index = RuntimeOperationRecovery.Recover(instance, new(), database, lease, roots);
        var clock = new ScheduleNativeFixture.FrozenScheduleClock(DateTimeOffset.UtcNow);
        var now = clock.GetUtcNow();
        var lifecycle = new HostLifecycle(index, clock);
        var resources = new ResourceLeaseManager(lifecycle);
        var admission = new ExecutionAdmissionService(instance, database, new(), lease, resources, index, new(), new(5, 5, 5),
            null, roots, null, null);
        admission.ConfigureSimulationExtensions(session.Extensions!.ReadStates);
        var definitions = new AutomationDefinitionStore(database);
        var catalog = definitions.Read();
        var queue = catalog.Queues.Single(item => item.Order == 2);
        var schedule = new AutomationSchedule(Guid.NewGuid(), 0, queue.Id, true, "UTC", [(int)now.DayOfWeek], now.Hour * 60 + now.Minute);
        var change = new AutomationChanges(catalog.Revision, [], [], [], [], [], [schedule], []);
        definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "test", change), change, now);
        await using var simulator = new DebugExecutionSimulator(instance, database, lease, admission, new(instance.InstanceId), session.Seed,
            error => throw new InvalidOperationException("Simulated schedule writer failed.", error));
        simulator.Configure(DebugExecutionSpeed.Instant, DebugExecutionOutcome.Succeed);
        var scheduler = new PersistentScheduleService(instance, database, lease, resources, lifecycle, index, admission, clock, null, null);
        try
        {
            scheduler.Start(simulator);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (simulator.Read(null).Count == 0 && scheduler.IsRunning) await Task.Delay(20, deadline.Token);
            Assert.Null(scheduler.FailureCode);
            var active = Assert.Single(simulator.Read(null));
            Assert.Equal("auto", active.Display?.Mode);
            var operations = new OperationQueryService(instance, lease, database);
            Assert.Null(operations.Read(active.OperationId, "test"));
            Assert.Equal(active.AttemptId, operations.Read(active.OperationId, ScheduleMinuteCodec.Subject)?.AttemptId);
            while (simulator.Read(null).Count != 0) await Task.Delay(20, deadline.Token);
            Assert.Equal("auto", new ExecutionLogReader(instance, database, new()).ReadArchivedReport(active.RunId, active.AttemptId).Display?.Mode);
            using var connection = NexusStateDatabase.OpenCurrent(instance, readOnly: true);
            Assert.Equal(56L, DatabaseConnections.Scalar(connection, "SELECT count(*) FROM sqlite_schema WHERE type='table' AND name NOT LIKE 'sqlite_%';"));
        }
        finally { await scheduler.StopAsync(); }
    }

    private sealed record ExecutionSamples(long Catalog, long Settings, Guid[] Scripts, Guid Binding, Guid User, Guid Queue, Guid DependencyQueue,
        Guid CappedBinding, Guid DisabledBinding);

    private static async Task<ExecutionSamples> ExecutionFixture(HttpClient client)
    {
        using var automation = await Json(client, "/control/v1/automation");
        var root = automation.RootElement;
        var bundle = root.GetProperty("bundle");
        var scripts = bundle.GetProperty("scripts").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ToArray();
        var bindings = bundle.GetProperty("bindings").EnumerateArray().ToArray();
        var binding = bindings.First(item => item.GetProperty("scriptId").GetGuid() == scripts[0] && item.GetProperty("enabled").GetBoolean());
        var queues = bundle.GetProperty("queues").EnumerateArray().ToArray();
        using var settings = await Json(client, "/control/v1/settings");
        return new(root.GetProperty("catalogRevision").GetInt64(), settings.RootElement.GetProperty("saved").GetProperty("revision").GetInt64(),
            scripts, binding.GetProperty("id").GetGuid(), binding.GetProperty("userId").GetGuid(),
            queues[2].GetProperty("id").GetGuid(), queues[3].GetProperty("id").GetGuid(),
            bindings.First(item => item.TryGetProperty("maximumSuccessfulRunsPerDay", out var maximum) && maximum.GetInt32() == 1).GetProperty("id").GetGuid(),
            bindings.First(item => !item.GetProperty("enabled").GetBoolean()).GetProperty("id").GetGuid());
    }

    private static object Selection(ExecutionSamples fixture, object target) => new
    {
        format = "nexus.control.execution-selection", version = 1,
        expectedCatalogRevision = fixture.Catalog, expectedSettingsRevision = fixture.Settings, target
    };

    private static object MediaGrant(Guid runId, Guid attemptId) => new
    { format = "nexus.control.media-grant", version = 1, runId, attemptId };

    private static async Task AssertPreview(HttpClient client, object selection, bool runnable, string? reason = null)
    {
        using var preview = await PostPlugin(client, Execution + "/preview", selection);
        Assert.Equal(runnable, preview.RootElement.GetProperty("hasRunnable").GetBoolean());
        if (reason is not null) Assert.Contains(preview.RootElement.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("reasonCode").GetString() == reason);
    }

    private static async Task<int> PreviewSuccessCount(HttpClient client, object selection)
    {
        using var preview = await PostPlugin(client, Execution + "/preview", selection);
        return Assert.Single(preview.RootElement.GetProperty("items").EnumerateArray()).GetProperty("successfulRunsToday").GetInt32();
    }

    private static HttpClient ExecutionClient(Uri address) => new() { BaseAddress = address, Timeout = TimeSpan.FromSeconds(15) };

    private static IPAddress RemoteAddress() => NetworkInterface.GetAllNetworkInterfaces().Where(item => item.OperationalStatus == OperationalStatus.Up)
        .SelectMany(item => item.GetIPProperties().UnicastAddresses).Select(item => item.Address)
        .First(item => item.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(item));

    private static async Task<int> ExecutionHostPid(HttpClient client)
    {
        using var status = await Json(client, "/control/v1/status");
        return status.RootElement.GetProperty("processId").GetInt32();
    }

    private static async Task<(Guid Operation, Guid Run, Guid Attempt)> StartExecution(HttpClient client, object selection)
    {
        var operation = Guid.NewGuid();
        using var response = await PostExecution(client, Execution + "/start/" + operation, selection);
        return (operation, response.RootElement.GetProperty("runId").GetGuid(), response.RootElement.GetProperty("attemptId").GetGuid());
    }

    private static async Task CancelExecution(HttpClient client, Guid operation, Guid run, Guid attempt, string kind)
    {
        var cancelId = Guid.NewGuid();
        var request = new { format = "nexus.control.execution-cancellation", version = 1, runId = run, attemptId = attempt };
        var path = $"{Execution}/{operation}/cancel/{cancelId}";
        await AssertPluginError(client, path, request with { attemptId = Guid.NewGuid() }, HttpStatusCode.Conflict, "operation_conflict");
        using var response = await PostExecution(client, path, request);
        Assert.Equal(attempt, response.RootElement.GetProperty("attemptId").GetGuid());
        using var replay = await PostExecution(client, path, request);
        Assert.False(replay.RootElement.GetProperty("acceptance").GetProperty("isNew").GetBoolean());
        using var receipt = await Json(client, $"{Operations}/{cancelId}");
        Assert.Equal(kind, receipt.RootElement.GetProperty("kind").GetString());
        Assert.Equal("completed", receipt.RootElement.GetProperty("status").GetString());
        Assert.Equal(attempt, receipt.RootElement.GetProperty("attemptId").GetGuid());
    }

    private static async Task<JsonDocument> PostExecution(HttpClient client, string path, object request)
    {
        using var response = await client.PostAsJsonAsync(path, request);
        var responseBody = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Accepted, $"{path} {response.StatusCode} {responseBody}");
        return JsonDocument.Parse(responseBody);
    }

    private static async Task WaitForState(HttpClient client, string path, Func<JsonElement, bool> matches)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (true)
        {
            using var state = JsonDocument.Parse(await client.GetStringAsync(path, deadline.Token));
            if (matches(state.RootElement)) return;
            await Task.Delay(100, deadline.Token);
        }
    }

    private static async Task AssertLogFrames(HttpClient client, string path, string role)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(deadline.Token));
        using var tail = ParseLogEvent(await reader.ReadLineAsync(deadline.Token), "tail");
        var root = tail.RootElement;
        Assert.Equal(role, root.GetProperty("key").GetProperty("role").GetString());
        Assert.Equal("", await reader.ReadLineAsync(deadline.Token));
        using var frame = ParseLogEvent(await reader.ReadLineAsync(deadline.Token), "frame");
        Assert.Equal(root.GetProperty("data").GetProperty("observedEnd").GetInt64(),
            frame.RootElement.GetProperty("data").GetProperty("observedOffset").GetInt64());
    }

    private static async Task AssertClosedLogTail(HttpClient client, string path, string role)
    {
        using var response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        using var tail = ParseLogEvent(await reader.ReadLineAsync(), "tail");
        Assert.Equal(role, tail.RootElement.GetProperty("key").GetProperty("role").GetString());
        Assert.True(tail.RootElement.GetProperty("data").GetProperty("isComplete").GetBoolean());
    }

    private static async Task<(DateTimeOffset At, string Digest)> ReadFrame(HttpClient client, string preview)
    {
        using var response = await client.GetAsync(preview + "/frame");
        response.EnsureSuccessStatusCode();
        Assert.Equal("image/png", response.Content.Headers.ContentType?.MediaType);
        var png = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
        var digest = response.Headers.GetValues("X-Content-Sha256").Single();
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(png)), digest);
        Assert.Equal("320", response.Headers.GetValues("X-Image-Width").Single());
        Assert.Equal("180", response.Headers.GetValues("X-Image-Height").Single());
        return (DateTimeOffset.Parse(response.Headers.GetValues("X-Captured-At").Single(), System.Globalization.CultureInfo.InvariantCulture), digest);
    }
}
