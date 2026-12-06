using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using NexusPipeline.Core.Automation;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Emulation;
using NexusPipeline.Platform.Execution;
using System.Collections.Immutable;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class EmulatorControlTests
{
    [Fact]
    public async Task ResolvesLateProcessForAnUnchangedListener()
    {
        using var selected = new TcpListener(IPAddress.Loopback, 0);
        selected.Start();
        var port = ((IPEndPoint)selected.LocalEndpoint).Port;
        var clock = new CompletionControlledClock();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var root = Path.GetDirectoryName(Environment.ProcessPath!)!;
        var pending = new EmulatorTargetService.RuntimeEndpoint(root, null, [Path.GetFileName(Environment.ProcessPath!)]);
        var resolutions = 0;
        var verified = 0;
        var waiting = EmulatorTargetService.WaitForEndpointAsync(port, root, pending, () =>
            ValueTask.FromResult(Interlocked.Increment(ref resolutions) == 1 ? pending : pending with { ProcessId = Environment.ProcessId }),
            () => Interlocked.Increment(ref verified), clock, deadline.Token).AsTask();

        Assert.Equal(1, resolutions);
        Assert.False(waiting.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        await waiting.WaitAsync(deadline.Token);
        Assert.Equal(2, resolutions);
        Assert.Equal(1, verified);
    }

    [Fact(DisplayName = "The Runtime Wait Probes Only The Selected Loopback Endpoint And Rechecks Its Mapped Process")]
    public async Task WaitsForOnlyTheSelectedEndpoint()
    {
        using var selected = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        selected.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var port = ((IPEndPoint)selected.LocalEndPoint!).Port;
        using var other = new TcpListener(IPAddress.Loopback, 0);
        other.Start();
        var clock = new CompletionControlledClock();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var root = Path.GetDirectoryName(Environment.ProcessPath!)!;
        var admitted = new EmulatorTargetService.RuntimeEndpoint(root, null, [Path.GetFileName(Environment.ProcessPath!)]);
        var resolutions = 0;
        var verified = 0;
        var processId = Environment.ProcessId;
        var running = EmulatorTargetService.WaitForEndpointAsync(port, root, admitted, () =>
        {
            Interlocked.Increment(ref resolutions);
            return ValueTask.FromResult(admitted with { ProcessId = processId });
        }, () => Interlocked.Increment(ref verified), clock, deadline.Token).AsTask();
        for (var second = 0; second < 3; second++)
        {
            while (clock.NextDelay is null) await Task.Delay(10, deadline.Token);
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.False(running.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref resolutions));
        }
        selected.Listen(1);
        while (clock.NextDelay is null && !running.IsCompleted) await Task.Delay(10, deadline.Token);
        clock.Advance(TimeSpan.FromSeconds(1));
        await running.WaitAsync(deadline.Token);
        Assert.Equal(1, resolutions);
        Assert.Equal(1, verified);
    }

    [Theory]
    [InlineData("61", 17316, "127.0.0.1")]
    [InlineData("0", 16384, "127.0.0.1")]
    [InlineData("0", 17316, "192.0.2.1")]
    public void RejectsLiveMuMuMappingForAnotherPortGuestOrHost(string index, int port, string host)
    {
        var response = JsonSerializer.Serialize(new { index, adb_port = port, adb_host_ip = host,
            is_android_started = true, is_process_started = true });
        Assert.Equal("emulator_mapping_changed", Assert.Throws<IOException>(() =>
            MuMuInfoParser.ReadLiveInstance(response, 0, "127.0.0.1:17316")).Message);
        var stopped = MuMuInfoParser.ReadLiveInstance("""
            {"index":"0","is_android_started":false,"is_process_started":false}
            """, 0, "127.0.0.1:17316");
        Assert.False(stopped.HasMapping);
        Assert.Equal(MuMuInstanceState.Stopped, stopped.State);
        var live = MuMuInfoParser.ReadLiveInstance("""
            {"index":"0","is_android_started":true,"is_process_started":true,"adb_host_ip":"127.0.0.1","adb_port":17316}
            """, 0, "127.0.0.1:17316");
        Assert.True(live.HasMapping);
        Assert.Equal(MuMuInstanceState.Ready, live.State);
    }

    [Fact]
    public async Task MuMuListenerRequiresLiveMappingForSelectedGuest()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var image = Environment.ProcessPath!;
        var root = Path.GetDirectoryName(image)!;
        var admission = new EmulatorTargetService.RuntimeEndpoint(root, null, [Path.GetFileName(image)], false,
            new(MuMuInstanceState.Stopped, false));
        var probes = 0;
        await Assert.ThrowsAsync<IOException>(() => EmulatorTargetService.WaitForEndpointAsync(port, root, admission, () =>
        {
            probes++;
            _ = MuMuInfoParser.ReadLiveInstance("""
                {"index":"61","is_android_started":true,"is_process_started":true,"adb_host_ip":"127.0.0.1","adb_port":17316}
                """, 0, $"127.0.0.1:{port}");
            return ValueTask.FromResult(admission);
        }, () => throw new InvalidOperationException("listener admitted without guest mapping"), TimeProvider.System, default).AsTask());
        Assert.Equal(1, probes);
    }

    [Fact]
    public async Task InUseResponseFitsTheClientErrorLimit()
    {
        var references = Enumerable.Range(0, 4096).Select(_ => new EmulatorScriptReference(Guid.NewGuid(), new('中', 120))).ToImmutableArray();
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.MapGet("/{access}", (string access) => ControlErrors.EmulatorInUse(new(references), access == "read"));
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new(address) };
        using var response = await client.GetAsync("/read");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var bytes = await response.Content.ReadAsByteArrayAsync();
        Assert.InRange(bytes.Length, 1, 48 * 1024);
        using var json = new NexusPipeline.Platform.Serialization.ContractReader().Read(bytes, "control-error.schema.json");
        Assert.Equal(4096, json.RootElement.GetProperty("totalCount").GetInt32());
        Assert.Equal(50, json.RootElement.GetProperty("referencingScripts").GetArrayLength());
        using var hidden = await client.GetAsync("/write");
        using var hiddenJson = JsonDocument.Parse(await hidden.Content.ReadAsByteArrayAsync());
        Assert.False(hiddenJson.RootElement.TryGetProperty("referencingScripts", out _));
        Assert.False(hiddenJson.RootElement.TryGetProperty("totalCount", out _));
    }

    [Fact(DisplayName = "Actual Http And Resident CLI Share The Original Installed Provider Discovery And Reject Forged Support Flags And Stale Catalog Revisions")]
    public async Task UsesDiscoveryOwner()
    {
        using var fixture = new EmulatorRuntimeFixture();
        var source = fixture.Runtime.Source; var catalog = source.Definitions.Read();
        var builder = WebApplication.CreateSlimBuilder(); builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        var authority = new ControlAuthentication(source.Instance.InstanceId, false, null, source.Settings.Read, null!, TimeProvider.System, null, default);
        app.Use(ControlExceptionBoundary.InvokeAsync); app.Use(authority.InvokeAsync); new EmulatorControl(authority, fixture.Emulators, new()).Map(app);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new(address) };
        var body = new JsonObject { ["format"] = "nexus.control.emulator-discover", ["version"] = 1,
            ["expectedCatalogRevision"] = catalog.Revision, ["rootIds"] = new JsonArray(catalog.Roots.Single(root => root.Path == fixture.Runtime.Directory).Id.ToString("D")) };
        using (var response = await http.PostAsJsonAsync("/control/v1/automation/emulators/discover", body))
        {
            response.EnsureSuccessStatusCode(); using var result = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync());
            Assert.Equal(catalog.Revision, result.RootElement.GetProperty("catalogRevision").GetInt64());

            var vendor = Assert.Single(result.RootElement.GetProperty("vendors").EnumerateArray(), row => row.GetProperty("vendor").GetString() == "ldplayer");
            var selected = Assert.Single(vendor.GetProperty("instances").EnumerateArray(), option => option.GetProperty("port").GetInt32() == fixture.Selected.Port);
            Assert.Equal(fixture.Selected.Identification.Generation, selected.GetProperty("identification").GetProperty("generation").GetString());
        }
        var input = Path.Combine(source.Root, "模拟器发现.json"); File.WriteAllText(input, body.ToJsonString());
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("NEXUS_TEST_HOST_EXE")!)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var value in new[] { "control", "emulator-discover", "--address", address, "--input", input }) start.ArgumentList.Add(value);
        using var process = Process.Start(start)!; var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); }
        finally { if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); } }
        Assert.Equal(0, process.ExitCode); Assert.Empty(await errors);
        using (var reply = JsonDocument.Parse(await output)) Assert.Equal(200, reply.RootElement.GetProperty("status").GetInt32());
        body["supportsAndroid"] = true;
        using (var invalid = await http.PostAsJsonAsync("/control/v1/automation/emulators/discover", body)) Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        body.Remove("supportsAndroid"); body["expectedCatalogRevision"] = catalog.Revision - 1;
        using (var conflict = await http.PostAsJsonAsync("/control/v1/automation/emulators/discover", body)) Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        var script = catalog.Scripts.Single(value => value.Id == source.ScriptId);
        fixture.Emulators.RequireAndroid(script);
        Assert.Throws<IOException>(() => fixture.Emulators.RequireAndroid(script with { Kind = AutomationKind.Specialized, ExtensionId = "emulator-support" }));
    }
}
