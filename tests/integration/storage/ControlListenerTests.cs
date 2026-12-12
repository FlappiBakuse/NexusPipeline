using System.ComponentModel;
using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Settings;
using NexusPipeline.Host.Composition;
using NexusPipeline.Platform.Networking;
using NexusPipeline.Platform.Storage;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ControlListenerTests
{
    [Theory]
    [InlineData(OperationalStatus.Up, NetworkInterfaceType.Ethernet, true)]
    [InlineData(OperationalStatus.Down, NetworkInterfaceType.Ethernet, false)]
    [InlineData(OperationalStatus.LowerLayerDown, NetworkInterfaceType.Ethernet, false)]
    [InlineData(OperationalStatus.Up, NetworkInterfaceType.Loopback, false)]
    public void OnlyProbesActiveNonLoopbackInterfaces(OperationalStatus status, NetworkInterfaceType type, bool expected)
        => Assert.Equal(expected, ControlListener.IsActiveInterface(status, type));

    [Fact]
    public void ReservesAnotherAutomaticPortWhenRemotePortIsOccupied()
    {
        var preferences = HostSettings.Default.Service with { WebPort = 0, AllowRemoteAccess = true };
        using var restart = ControlListener.PrepareRestart(preferences, 58731, null, false, port =>
        {
            Assert.Equal(58731, port);
            throw new Win32Exception(10048);
        });
        using var reserved = restart.TakeWeb();
        Assert.NotNull(reserved);
        Assert.Equal(new IPEndPoint(IPAddress.Any, restart.Port), reserved.LocalEndPoint);
    }

    [Fact]
    public void AutomaticListenerReturnsToPreferredPortAfterConflictClears()
    {
        using var first = new ControlListener(IPAddress.Loopback, 0, null, null);
        Assert.Equal(58731, first.Port);
        using var second = new ControlListener(IPAddress.Loopback, 0, null, null);
        Assert.NotEqual(first.Port, second.Port);
        Assert.Throws<Win32Exception>(() => new ControlListener(IPAddress.Loopback, 58731, null, null));
        first.Dispose();
        using var restart = ControlListener.PrepareRestart(HostSettings.Default.Service, second.Port, null, false);
        Assert.Equal(58731, restart.Port);
        using var next = new ControlListener(IPAddress.Loopback, restart.Port, null, restart);
        Assert.Equal(58731, next.Port);
    }

    [Fact]
    public void AutomaticPortDoesNotHideUnrelatedProbeErrors()
    {
        var saved = HostSettings.Default.Service with { AllowRemoteAccess = true };
        Assert.Throws<Win32Exception>(() => ControlListener.PrepareRestart(saved, 58731, null, false,
            _ => throw new Win32Exception(10049)));
    }

    [Fact]
    public void AutomaticListenerRespectsMcpReservation()
    {
        using var listener = new ControlListener(IPAddress.Loopback, 0, 58731, null);
        Assert.NotEqual(58731, listener.Port);
        using var socket = listener.CreateSocket(new IPEndPoint(IPAddress.Loopback, 58731));
        Assert.NotNull(socket.LocalEndPoint);
    }

    [Fact]
    public async Task LocalDiagnosticsRejectNonBrowserRepairsAndSkipDisabledListener()
    {
        var runtime = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!,
            "lan-" + Guid.NewGuid().ToString("N"), "runtime");
        await RuntimeStorageTests.WithHost(runtime, async address =>
        {
            using var client = new HttpClient { BaseAddress = address };
            const string path = "/control/v1/local/lan-access";
            using var result = JsonDocument.Parse(await client.GetStringAsync(path));
            Assert.Equal("inactive", result.RootElement.GetProperty("state").GetString());
            Assert.False(result.RootElement.TryGetProperty("adapters", out var adapters) && adapters.ValueKind == JsonValueKind.Object);
            using var repair = await client.PostAsync(path + "/repair", null);
            Assert.Equal(HttpStatusCode.Forbidden, repair.StatusCode);
            using var invalid = await client.GetAsync(path + "?port=1234");
            Assert.Equal(HttpStatusCode.Forbidden, invalid.StatusCode);
        });
    }

    [Fact]
    public void LanRepairIsLimitedToTheCurrentPrivateSubnetAndWebListener()
    {
        const string app = @"D:\NexusPipeline\NexusPipeline.exe";
        var target = new LanFirewall.Target("WLAN", "192.168.1.4", "192.168.1.0/255.255.255.0");
        dynamic rule = new System.Dynamic.ExpandoObject();
        rule.Action = 0;
        rule.Protocol = 6;
        rule.Name = rule.Description = "NexusPipeline.Host";
        rule.Profiles = 6;
        rule.LocalPorts = rule.RemotePorts = rule.LocalAddresses = rule.RemoteAddresses = "*";
        rule.InterfaceTypes = "All";
        rule.Interfaces = rule.Grouping = rule.ServiceName = null;
        rule.Enabled = true;
        var plan = LanFirewall.Evaluate(target, app, 58731, [rule], out var owned, out var block);
        Assert.True(plan.CanRepair);
        Assert.Null(owned);
        Assert.Same((object)rule, block);
        Assert.Equal(6, (int)rule.Profiles);
        rule.Protocol = 17;
        Assert.False(LanFirewall.Evaluate(target, app, 58731, [rule], out _, out _).CanRepair);
        rule.Protocol = 6;
        rule.LocalPorts = "1234";
        Assert.False(LanFirewall.Evaluate(target, app, 58731, [rule], out _, out _).CanRepair);
        rule.LocalPorts = "*";
        dynamic allow = new System.Dynamic.ExpandoObject();
        LanFirewall.Configure((object)allow, target, app, 58731, true);
        Assert.Equal(app, (string)allow.ApplicationName);
        Assert.Equal(2, (int)allow.Profiles);
        Assert.Equal(1, (int)allow.Direction);
        Assert.Equal(6, (int)allow.Protocol);
        Assert.Equal("58731", (string)allow.LocalPorts);
        Assert.Equal(target.Ip, (string)allow.LocalAddresses);
        Assert.Equal(target.Subnet, (string)allow.RemoteAddresses);
        Assert.Equal(target.Name, (string)allow.Interfaces[0]);
        LanFirewall.NarrowBlock(block!);
        Assert.Equal(4, (int)rule.Profiles);
        Assert.True((bool)rule.Enabled);
        Assert.Equal("allowed", LanFirewall.Evaluate(target, app, 58731, [allow], out _, out _).State);
        Assert.Equal("missing", LanFirewall.Evaluate(target, app, 60000, [allow], out _, out _).State);
    }

    [Theory]
    [InlineData("192.168.124.12", true)]
    [InlineData("10.20.1.2", true)]
    [InlineData("172.16.1.2", true)]
    [InlineData("172.32.1.2", false)]
    [InlineData("100.92.14.6", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.2.1", false)]
    public void OnlyPrivateIpv4CanBeProposedForFirewallRepair(string address, bool expected) =>
        Assert.Equal(expected, LanFirewall.IsPrivate(IPAddress.Parse(address)));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReportsAnOccupiedFixedPortWithoutStoppingHost(bool mcp)
    {
        var runtime = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!,
            "control-listener-" + Guid.NewGuid().ToString("N"), "runtime");
        using var occupied = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        occupied.Start();
        var port = ((IPEndPoint)occupied.LocalEndpoint).Port;
        await RuntimeStorageTests.WithHost(runtime, async address =>
        {
            using var client = new HttpClient { BaseAddress = address, Timeout = TimeSpan.FromSeconds(25) };
            using var settings = JsonDocument.Parse(await client.GetStringAsync("/control/v1/settings"));
            var saved = settings.RootElement.GetProperty("saved");
            var values = saved.GetProperty("values").Deserialize<HostSettings>(RuntimeDocumentFile.Json)!;
            var service = mcp ? values.Service with { McpEnabled = true, McpPort = port } : values.Service with { WebPort = port };
            using var updated = await client.PostAsJsonAsync("/control/v1/settings", new
            {
                format = "nexus.control.host-settings", version = 1, operationId = Guid.NewGuid(),
                expectedRevision = saved.GetProperty("revision").GetInt64(), values = values with { Service = service }
            }, RuntimeDocumentFile.Json);
            Assert.True(updated.IsSuccessStatusCode, await updated.Content.ReadAsStringAsync());

            using var rejected = await client.PostAsync($"/control/v1/maintenance/restart/{Guid.NewGuid():D}", null);
            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
            using var error = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
            Assert.Equal("host_restart_port_unavailable", error.RootElement.GetProperty("code").GetString());
            using var status = await client.GetAsync("/control/v1/status");
            Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        });
    }
}
