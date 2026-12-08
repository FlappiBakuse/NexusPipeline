using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using NexusPipeline.Platform.Networking;
using NexusPipeline.Platform.Processes;
using Xunit;

namespace NexusPipeline.WindowsTests;

public sealed class NativePeerTests
{
    [Fact(DisplayName = "Actual Established Loopback Pair Resolves To Its Kernel Owner")]
    public async Task ResolvesEstablishedOwner()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint);
        using var server = await listener.AcceptTcpClientAsync();
        var owner = LoopbackTcpPeer.Observe((IPEndPoint)server.Client.RemoteEndPoint!, (IPEndPoint)server.Client.LocalEndPoint!);
        Assert.Equal(TcpOwnerStatus.Matched, owner.Status);
        Assert.Equal(Environment.ProcessId, owner.ProcessId);
    }

}
