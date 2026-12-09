using System.ComponentModel;
using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Settings;
using NexusPipeline.Host.Composition;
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
    public void ReservesAnotherAutomaticPortWhenRemoteProbeFails()
    {
        using var current = new ControlListener(IPAddress.Loopback, 0, null, null);
        var preferences = HostSettings.Default.Service with { WebPort = 0, AllowRemoteAccess = true };
        using var restart = ControlListener.PrepareRestart(preferences, current.Port, null, false, port =>
        {
            Assert.Equal(current.Port, port);
            throw new Win32Exception(10049);
        });
        using var reserved = restart.TakeWeb();
        Assert.NotNull(reserved);
        Assert.NotEqual(current.Port, restart.Port);
        Assert.Equal(new IPEndPoint(IPAddress.Any, restart.Port), reserved.LocalEndPoint);
    }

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
