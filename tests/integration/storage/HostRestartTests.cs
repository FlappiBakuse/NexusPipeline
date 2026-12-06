using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Control;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Core.Settings;
using NexusPipeline.Host.Composition;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Host.Lifecycle;
using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Networking;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Security;
using NexusPipeline.Platform.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class HostRestartTests
{
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    public async Task RestartsSavedPort(bool changePort, bool externalDesktop, bool remote)
    {
        var executable = Environment.GetEnvironmentVariable("NEXUS_TEST_HOST_EXE") ?? throw new InvalidOperationException();
        var runtime = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "restart-" + Guid.NewGuid().ToString("N"));
        var token = remote ? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)) : null;
        var nic = token is null ? null : await SeedRemoteAsync(runtime, token);
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var item in new[] { "serve", "--runtime-root", runtime, "--port", "0" }) start.ArgumentList.Add(item);
        if (externalDesktop)
        {
            start.ArgumentList.Add("--native-client-pid");
            start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        start.Environment.Remove("DOTNET_STARTUP_HOOKS");
        using var parent = Process.Start(start) ?? throw new IOException("host_not_started");
        var errors = parent.StandardError.ReadToEndAsync();
        try
        {
            var line = await parent.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(string.IsNullOrEmpty(line));
            using var ready = JsonDocument.Parse(line!);
            var identity = ready.RootElement.GetProperty("instanceId").GetGuid();
            var address = ready.RootElement.GetProperty("address").GetString()!;
            using var client = new HttpClient { BaseAddress = new Uri(address), Timeout = TimeSpan.FromSeconds(40) };
            using var authenticated = nic is null ? null : RemoteClient(nic, new Uri(address).Port, token!);
            var initiating = authenticated ?? client;
            var origin = initiating.BaseAddress!.GetLeftPart(UriPartial.Authority);
            using var settings = JsonDocument.Parse(await client.GetStringAsync("/control/v1/settings/service"));
            var port = changePort ? FreePort() : new Uri(address).Port;
            var service = settings.RootElement.GetProperty("service").Deserialize<Dictionary<string, JsonElement>>()!;
            service["webPort"] = JsonSerializer.SerializeToElement(changePort ? port : 0);
            using var saved = await client.PostAsJsonAsync("/control/v1/settings/service", new
            {
                format = "nexus.control.service-settings", version = 1, operationId = Guid.NewGuid(),
                expectedRevision = settings.RootElement.GetProperty("revision").GetInt64(), service
            });
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            using var oldFeed = JsonDocument.Parse(await client.GetStringAsync("/control/v1/events/snapshot"));
            var stream = oldFeed.RootElement.GetProperty("streamId").GetGuid();
            var after = oldFeed.RootElement.GetProperty("sequence").GetInt64();
            using var events = await client.GetAsync($"/control/v1/events?streamId={stream:D}&afterSequence={after}",
                HttpCompletionOption.ResponseHeadersRead);
            Assert.Equal(HttpStatusCode.OK, events.StatusCode);
            var operation = Guid.NewGuid();
            if (authenticated is not null) await VerifyRemoteAdmissionAsync(authenticated);
            using var restart = await initiating.PostAsync("/control/v1/maintenance/restart/" + operation.ToString("D"), null);
            var response = await restart.Content.ReadAsStringAsync();
            if (externalDesktop)
            {
                Assert.Equal(HttpStatusCode.Conflict, restart.StatusCode);
                Assert.False(parent.HasExited);
                using var stillCurrent = JsonDocument.Parse(await client.GetStringAsync("/control/v1/events/snapshot"));
                Assert.Equal(stream, stillCurrent.RootElement.GetProperty("streamId").GetGuid());
                return;
            }
            Assert.True(restart.StatusCode == HttpStatusCode.Accepted, response);
            using var receipt = JsonDocument.Parse(response);
            Assert.Equal(operation, receipt.RootElement.GetProperty("operationId").GetGuid());
            Assert.Equal(identity, receipt.RootElement.GetProperty("instanceId").GetGuid());
            Assert.Equal(port, receipt.RootElement.GetProperty("port").GetInt32());
            Assert.Equal("restarting", receipt.RootElement.GetProperty("state").GetString());
            var pid = receipt.RootElement.GetProperty("processId").GetInt32();
            Assert.Equal(parent.Id, pid);
            var actual = ProcessIdentityReader.Read(pid);
            Assert.Equal(Path.GetFullPath(executable), actual.ImagePath, ignoreCase: true);
            var nextAddress = "http://127.0.0.1:" + port;
            using var next = new HttpClient { BaseAddress = new Uri(nextAddress), Timeout = TimeSpan.FromSeconds(2) };
            using var remoteNext = nic is null ? null : RemoteClient(nic, port, token!);
            var status = await WaitReadyAsync(next, parent, operation);
            using (status)
            {
                Assert.Equal(identity, status.RootElement.GetProperty("instanceId").GetGuid());
                Assert.Equal(pid, status.RootElement.GetProperty("processId").GetInt32());
            }
            Assert.Equal(actual, ProcessIdentityReader.Read(pid));
            var observation = "/control/v1/maintenance/restart/" + operation.ToString("D");
            using var observed = new HttpRequestMessage(HttpMethod.Get, observation);
            observed.Headers.Add("Origin", origin);
            using var readyReply = await (remoteNext ?? next).SendAsync(observed);
            Assert.Equal(HttpStatusCode.OK, readyReply.StatusCode);
            Assert.Equal(origin, Assert.Single(readyReply.Headers.GetValues("Access-Control-Allow-Origin")));
            using var unbound = new HttpRequestMessage(HttpMethod.Get, observation);
            unbound.Headers.Add("Origin", "http://localhost:" + new Uri(address).Port);
            using var denied = await next.SendAsync(unbound);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
            using var current = JsonDocument.Parse(await next.GetStringAsync("/control/v1/settings/service"));
            Assert.Equal(changePort ? port : 0, current.RootElement.GetProperty("service").GetProperty("webPort").GetInt32());
            using var newFeed = JsonDocument.Parse(await next.GetStringAsync("/control/v1/events/snapshot"));
            Assert.NotEqual(stream, newFeed.RootElement.GetProperty("streamId").GetGuid());
            if (remoteNext is not null)
                await VerifyRemoteObservationAsync(remoteNext, next, changePort, origin, observation, current.RootElement);
            Console.WriteLine($"restart: retained host={pid}; port={port}; instance={identity:D}");
        }
        finally
        {
            if (!parent.HasExited) { parent.Kill(); await parent.WaitForExitAsync(); }
            Console.WriteLine(await errors);
        }
    }

    private static HttpClient RemoteClient(string nic, int port, string token) => new(new SocketsHttpHandler { UseProxy = false })
    {
        BaseAddress = new Uri($"http://{nic}:{port}"), Timeout = TimeSpan.FromSeconds(30),
        DefaultRequestHeaders = { Authorization = new AuthenticationHeaderValue("Bearer", token) }
    };

    [Fact]
    public async Task BoundsRemoteRestartWhileBearerVerificationWaitsForPublication()
    {
        using var fixture = new ExtensionCatalogFixture();
        var secrets = new SecretFieldService(fixture.Instance, fixture.Database, fixture.Lease,
            fixture.Resources, fixture.Index, fixture.Contracts);
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        using var bearer = new SecretValue(token);
        await secrets.ApplyAsync(Guid.NewGuid(), SecretFieldKey.HostControlBearer(fixture.Instance.InstanceId),
            0, SecretDisposition.Set, bearer, default);
        using var verifier = new ControlBearerVerifier(fixture.Instance, fixture.Database, fixture.Lease, fixture.Index, secrets);
        var settings = HostSettings.Default with { Service = HostSettings.Default.Service with { AllowRemoteAccess = true } };
        using var listener = new ControlListener(IPAddress.Any, 0, null, null);
        var addresses = NetworkAccessAddresses.Read(listener.Port);
        var address = new Uri(addresses.Lan.Concat(addresses.Public).First());
        await using var app = RestartApplication(listener, IPAddress.Any);
        var transition = new HostServiceRestart(null);
        var roots = new PayloadApplyRoots(fixture.Instance.RuntimeRoot, fixture.Instance.RuntimeRoot);
        await using var controller = new HostMaintenanceController(fixture.Instance, fixture.Database, fixture.Lease, fixture.Contracts,
            roots, fixture.Lifecycle, fixture.Resources, app.Lifetime, null, null, null, null, null,
            transition, null, listener.Port, null, true);
        var authority = new ControlAuthentication(fixture.Instance.InstanceId, true, null,
            () => new(0, settings), verifier, TimeProvider.System, transition.Previous, app.Lifetime.ApplicationStopping);
        app.Use(ControlExceptionBoundary.InvokeAsync);
        app.Use(authority.InvokeAsync);
        new MaintenanceControl(authority, controller, transition).Map(app);
        await app.StartAsync();
        using var client = RemoteClient(address.Host, listener.Port, token);
        var operation = Guid.NewGuid();
        var path = $"/control/v1/maintenance/restart/{operation:D}";
        using var authenticated = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, authenticated.StatusCode);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var publication = Task.Run(() => fixture.Lease.PublishExecution(() =>
        {
            entered.SetResult();
            release.Task.WaitAsync(TimeSpan.FromSeconds(35)).GetAwaiter().GetResult();
        }));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var queued = fixture.Lease.WaitForNextExecutionPublication();
            var elapsed = Stopwatch.StartNew();
            var posting = client.PostAsync(path, null);
            await queued.WaitAsync(TimeSpan.FromSeconds(5));
            using var response = await posting;
            Assert.InRange(elapsed.Elapsed, TimeSpan.FromSeconds(22), TimeSpan.FromSeconds(29));
            Assert.False(publication.IsCompleted);
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            using var error = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal("host_restart_unavailable", error.RootElement.GetProperty("code").GetString());
            Assert.Equal(operation, error.RootElement.GetProperty("operationId").GetGuid());
            Assert.Null(transition.Next);
            Assert.Equal(HostLifecyclePhase.Running, fixture.Lifecycle.Phase);
        }
        finally { release.TrySetResult(); await publication; }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitsForCleanupAdmission(bool unresolved)
    {
        using var package = new BoundPackageFixture("data-specialized");
        package.Publish();
        var instance = package.Catalog.Instance;
        var contracts = package.Catalog.Contracts;
        var roots = new PayloadApplyRoots(Path.Combine(package.Root, "host"), Path.Combine(instance.RuntimeRoot, "extensions"));
        Directory.CreateDirectory(roots.ExtensionPayloadRoot);
        var producer = await SeedCleanupProducerAsync(package, roots);
        using var lease = InstanceLease.Acquire(instance, contracts);
        var database = NexusStateDatabase.OpenExisting(instance, Path.Combine(package.Root, "inspection"),
            new JournalStartupAdmission(instance, contracts, roots, null, null), null);
        var index = new StartupJournalRecovery(instance, contracts, database, roots, null).Recover(lease);
        Assert.Equal(new WriterStopObservation(true, WriterState.Stopped), new JournalWriterStore(database).Observe(producer));
        var lifecycle = new HostLifecycle(index, TimeProvider.System);
        var resources = new ResourceLeaseManager(lifecycle);
        await using var extensions = new ExtensionRuntimeLifecycle(instance, database, lease,
            contracts, roots, resources, index, new(), null);
        await using var packages = new ExtensionPackageService(instance, database, lease,
            contracts, roots, resources, index, extensions, createClient: null);
        using var listener = new ControlListener(IPAddress.Loopback, 0, null, null);
        await using var app = RestartApplication(listener, IPAddress.Loopback);
        var transition = new HostServiceRestart(null);
        await using var controller = new HostMaintenanceController(instance, database, lease, contracts,
            roots, lifecycle, resources, app.Lifetime, null, null, null, null, null,
            transition, packages, listener.Port, null, false);
        var requestEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Use((context, next) =>
        {
            var handling = next(context);
            if (HttpMethods.IsPost(context.Request.Method)) requestEntered.TrySetResult();
            return handling;
        });
        MapRestart(app, instance.InstanceId, controller, transition);
        await app.StartAsync();
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{listener.Port}") };
        var journals = new OperationRecoveryStore(database);
        var cleanupId = ExtensionWorkRequest.PageOperation(instance.InstanceId, producer, null);
        var observer = new HeldCleanup(journals, cleanupId, unresolved);
        packages.StartCleanup(observer);
        var operation = Guid.NewGuid();
        var path = $"/control/v1/maintenance/restart/{operation:D}";
        Task<HttpResponseMessage> posting;
        try
        {
            await observer.ReachedRemoval.Task.WaitAsync(TimeSpan.FromSeconds(45));
            var activity = lifecycle.ReadCompletionActivity();
            Assert.True(activity.Operations > activity.ReferencingOperations);
            Assert.True(activity.Isolations > 0);
            using var cancellation = new CancellationTokenSource();
            var request = new AuthenticatedControlRequest(ControlOrigin.Local, "local:fixture", null, () => new(false, false));
            var cancelled = controller.RestartAsync(Guid.NewGuid(), client.BaseAddress!.GetLeftPart(UriPartial.Authority),
                request, new DefaultHttpContext().Response, cancellation.Token);
            Assert.False(cancelled.IsCompleted);
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
            Assert.Equal(HostLifecyclePhase.Running, lifecycle.Phase);
            posting = client.PostAsync(path, null);
            await requestEntered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.False(posting.IsCompleted);
        }
        finally { observer.Release.TrySetResult(); }

        using var response = await posting;
        if (unresolved)
        {
            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            Assert.NotEmpty(index.Current.Isolations);
            Assert.Equal(HostLifecyclePhase.Running, lifecycle.Phase);
            using var stillAvailable = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, stillAvailable.StatusCode);
            return;
        }

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Empty(index.Current.Isolations);
        var journal = Assert.Single(journals.ReadHistory(false, ""), item => item.OperationId == cleanupId);
        Assert.Equal(JournalKind.FileCleanup, journal.Kind);
        Assert.Equal(JournalPhase.Committed, journal.Phase);
        var target = Assert.IsType<HostRestartTarget>(transition.Next);
        using var reservation = target.Listener;
        await app.StopAsync();
        using var replacement = new ControlListener(IPAddress.Loopback, target.Reply.Port, null, reservation);
        await using var next = RestartApplication(replacement, IPAddress.Loopback);
        var restarted = new HostServiceRestart(target);
        MapRestart(next, instance.InstanceId, controller, restarted);
        await next.StartAsync(); restarted.Ready();
        using var ready = JsonDocument.Parse(await client.GetStringAsync(path));
        Assert.Equal("ready", ready.RootElement.GetProperty("state").GetString());
        Assert.Equal(Environment.ProcessId, ready.RootElement.GetProperty("processId").GetInt32());
        Assert.Equal(instance.InstanceId, ready.RootElement.GetProperty("instanceId").GetGuid());
    }

    private static async Task<Guid> SeedCleanupProducerAsync(BoundPackageFixture package, PayloadApplyRoots roots)
    {
        var instance = package.Catalog.Instance;
        var input = Path.Combine(package.Root, "work-input.json");
        var report = Path.Combine(package.Root, "work-report.json");
        var removeOperation = Guid.NewGuid();
        File.WriteAllBytes(input, JsonSerializer.SerializeToUtf8Bytes(new
        {
            Instance = instance, package.Archive, PublicKey = package.Catalog.Signer.ExportSubjectPublicKeyInfo(),
            InitialOperationId = package.OperationId, RemoveOperationId = removeOperation,
            Roots = roots, Point = "producer-committed", Report = report
        }));
        package.Catalog.Lease.Dispose();
        using var writer = new OwnedCrashProcess();
        writer.Start(["extension-work-recovery", input], package.Root, instance.InstanceId,
            removeOperation, Path.Combine(package.Root, "native-owner.json"));
        var committed = await writer.ReadReportAsync(report, TimeSpan.FromSeconds(90));
        Assert.Equal(0, await writer.AwaitExitAsync());
        return committed.GetProperty("ProducerJournalId").GetGuid();
    }

    private static WebApplication RestartApplication(ControlListener listener, IPAddress address)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseSockets(options => options.CreateBoundListenSocket = listener.CreateSocket);
        builder.WebHost.ConfigureKestrel(options => options.Listen(address, listener.Port));
        return builder.Build();
    }

    private static void MapRestart(WebApplication app, Guid instanceId, HostMaintenanceController controller, HostServiceRestart restart)
    {
        var authority = new ControlAuthentication(instanceId, false, null, () => new(0, HostSettings.Default),
            null!, TimeProvider.System, restart.Previous, app.Lifetime.ApplicationStopping);
        app.Use(ControlExceptionBoundary.InvokeAsync);
        app.Use(authority.InvokeAsync);
        new MaintenanceControl(authority, controller, restart).Map(app);
    }

    private sealed class HeldCleanup(OperationRecoveryStore journals, Guid cleanupId, bool unresolved) : ICleanupPersistenceObserver
    {
        internal TaskCompletionSource ReachedRemoval { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Reached(CleanupPersistencePoint point, Guid journal, long revision, JournalPhase phase)
        {
            if (point != CleanupPersistencePoint.FileRemoved || journals.ReadJournal(journal).OperationId != cleanupId ||
                !ReachedRemoval.TrySetResult()) return;
            Release.Task.WaitAsync(TimeSpan.FromSeconds(45)).GetAwaiter().GetResult();
            if (unresolved) throw new IOException("fixture_cleanup_interrupted");
        }
    }

    private static async Task<string> SeedRemoteAsync(string runtime, string token)
    {
        var executable = Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE") ?? throw new InvalidOperationException();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("control-bearer-seed"); start.ArgumentList.Add(runtime);
        using var process = Process.Start(start) ?? throw new IOException("bearer_fixture_not_started");
        await process.StandardInput.WriteAsync(token); process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await process.WaitForExitAsync(deadline.Token);
        Assert.True(process.ExitCode == 0, await errors);
        using var result = JsonDocument.Parse(await output);
        var instance = new InstanceRoot(new()).OpenOrCreate(runtime);
        using var lease = InstanceLease.Acquire(instance, new());
        var settings = new HostSettingsStore(lease.OpenState());
        var before = settings.Read();
        var change = new HostSettingsChange(before.Revision, before.Values with
            { Service = before.Values.Service with { AllowRemoteAccess = true } });
        settings.Commit(HostSettingsStore.Identity(Guid.NewGuid(), "restart-fixture", change), change, DateTimeOffset.UtcNow);
        return result.RootElement.GetProperty("addresses").EnumerateArray().First().GetString()!;
    }

    private static async Task VerifyRemoteAdmissionAsync(HttpClient remote)
    {
        using var publicClient = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = remote.BaseAddress };
        using var script = await publicClient.GetAsync("/control/v1/maintenance/restart-observer.js");
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);
        Assert.Contains("connect-src", Assert.Single(script.Headers.GetValues("Content-Security-Policy")));
        using var notPublic = await publicClient.GetAsync("/control/v1/maintenance/restart-observer.js?x=1");
        Assert.Equal(HttpStatusCode.Unauthorized, notPublic.StatusCode);
        foreach (var path in new[] { "/feed/stable/refresh", "/prepare", $"/operations/{Guid.NewGuid():D}/start" })
        {
            using var update = await remote.PostAsync("/control/v1/maintenance" + path, null);
            Assert.Equal(HttpStatusCode.Forbidden, update.StatusCode);
        }
    }

    private static async Task VerifyRemoteObservationAsync(HttpClient remote, HttpClient local, bool moved, string origin,
        string path, JsonElement settings)
    {
        if (moved)
        {
            using var unauthenticated = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = remote.BaseAddress };
            using var preflight = await Preflight(path, origin, "GET", "authorization");
            Assert.Equal(HttpStatusCode.NoContent, preflight.StatusCode);
            Assert.Equal(origin, Assert.Single(preflight.Headers.GetValues("Access-Control-Allow-Origin")));
            Assert.Equal("GET", Assert.Single(preflight.Headers.GetValues("Access-Control-Allow-Methods")));
            Assert.Equal("Authorization", Assert.Single(preflight.Headers.GetValues("Access-Control-Allow-Headers")));
            Assert.Equal(["Origin", "Access-Control-Request-Method", "Access-Control-Request-Headers"], preflight.Headers.Vary);
            foreach (var attempt in new[] { (path + "?x=1", origin, "GET", "Authorization"),
                (path + "x", origin, "GET", "Authorization"), (path, "http://untrusted.invalid", "GET", "Authorization"),
                (path, origin, "POST", "Authorization"), (path, origin, "GET", "Authorization, X-Extra") })
            {
                using var denied = await Preflight(attempt.Item1, attempt.Item2, attempt.Item3, attempt.Item4);
                Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
                Assert.False(denied.Headers.Contains("Access-Control-Allow-Origin"));
            }

            async Task<HttpResponseMessage> Preflight(string target, string from, string method, string headers)
            {
                using var request = new HttpRequestMessage(HttpMethod.Options, target);
                request.Headers.Add("Origin", from);
                request.Headers.Add("Access-Control-Request-Method", method);
                request.Headers.Add("Access-Control-Request-Headers", headers);
                return await unauthenticated.SendAsync(request);
            }
        }

        using var change = new HttpRequestMessage(HttpMethod.Post, "/control/v1/local/control-token/change-from-settings")
        {
            Content = new StringContent(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), Encoding.UTF8, "text/plain")
        };
        change.Headers.Add("Origin", local.BaseAddress!.GetLeftPart(UriPartial.Authority));
        change.Headers.Add("Sec-Fetch-Site", "same-origin");
        change.Headers.Add("Nexus-Operation-Id", Guid.NewGuid().ToString("D"));
        change.Headers.Add("Nexus-Expected-Revision", "1");
        change.Headers.Add("Nexus-Secret-Disposition", "set");
        using var changed = await local.SendAsync(change);
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        await CheckDenied(HttpStatusCode.Unauthorized);

        var service = settings.GetProperty("service").Deserialize<Dictionary<string, JsonElement>>()!;
        service["allowRemoteAccess"] = JsonSerializer.SerializeToElement(false);
        using var disabled = await local.PostAsJsonAsync("/control/v1/settings/service", new
        {
            format = "nexus.control.service-settings", version = 1, operationId = Guid.NewGuid(),
            expectedRevision = settings.GetProperty("revision").GetInt64(), service
        });
        Assert.Equal(HttpStatusCode.OK, disabled.StatusCode);
        await CheckDenied(HttpStatusCode.Forbidden);

        async Task CheckDenied(HttpStatusCode expected)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add("Origin", origin);
            using var response = await remote.SendAsync(request);
            Assert.Equal(expected, response.StatusCode);
            Assert.Equal(origin, Assert.Single(response.Headers.GetValues("Access-Control-Allow-Origin")));
            Assert.Equal("Origin", Assert.Single(response.Headers.Vary));
        }
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
        finally { listener.Stop(); }
    }

    private static async Task<JsonDocument> WaitReadyAsync(HttpClient client, Process process, Guid operation)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!deadline.IsCancellationRequested)
        {
            Assert.False(process.HasExited, "The service restart must retain the original process");
            try
            {
                using var response = await client.GetAsync("/control/v1/maintenance/restart/" + operation.ToString("D"), deadline.Token);
                if (response.IsSuccessStatusCode)
                {
                    using var ready = JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token));
                    Assert.Equal("ready", ready.RootElement.GetProperty("state").GetString());
                    return JsonDocument.Parse(await client.GetStringAsync("/control/v1/status", deadline.Token));
                }
            }
            catch (HttpRequestException) { }
            catch (OperationCanceledException) when (!deadline.IsCancellationRequested) { }
            await Task.Delay(50, deadline.Token);
        }
        throw new TimeoutException("restart_listener_not_ready");
    }
}
