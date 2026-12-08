using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using NexusPipeline.Core.Secrets;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Networking;
using NexusPipeline.TestFixtures;
using Xunit;

namespace NexusPipeline.WindowsTests;

public sealed class HttpProbeTests
{
    [Theory(DisplayName = "A Real Compressed Body Is Bounded By Decoded Bytes And Only The Extra Byte Marks Truncation")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BoundsDecodedBodies(bool extra)
    {
        const int decodedLimit = 2 * 1024 * 1024;
        var body = Enumerable.Repeat((byte)0xff, decodedLimit + (extra ? 1 : 0)).ToArray();
        var compressed = Compress(body, "gzip");
        Assert.InRange(compressed.Length, 1, decodedLimit / 10);
        await using var server = new NativeHttpFixture(_ => new(200, compressed,
            new Dictionary<string, string> { ["Content-Encoding"] = "gzip" }));
        using var client = ProbeHttpClient.Create(new(ProxyMode.None, null, ""), null);
        var result = await Get(server.Address, client);
        Assert.True(result.Ok); Assert.Equal(extra, result.Truncated);
        Assert.Equal(decodedLimit, result.Body.Length);
        Assert.All(result.Body, character => Assert.Equal('\ufffd', character));
    }

    private sealed class ForcedProxy(Uri address) : IWebProxy
    {
        public ICredentials? Credentials { get; set; }
        public Uri GetProxy(Uri destination) => address;
        public bool IsBypassed(Uri host) => false;
    }

    private static Task<HttpGetObservation> Get(Uri address, HttpClient client, CancellationToken cancellation = default, int timeout = 15000)
        => HttpGetProbe.CaptureAsync(HttpGetProbe.Read(JsonSerializer.SerializeToElement(new { url = address.ToString(), timeoutMs = timeout })), client, cancellation);

    private static byte[] Compress(byte[] bytes, string encoding)
    {
        if (encoding == "identity") return bytes;
        using var output = new MemoryStream();
        using (Stream compression = encoding == "gzip" ? new GZipStream(output, CompressionLevel.Fastest, leaveOpen: true) :
                   new DeflateStream(output, CompressionLevel.Fastest, leaveOpen: true)) compression.Write(bytes);
        return output.ToArray();
    }
}
