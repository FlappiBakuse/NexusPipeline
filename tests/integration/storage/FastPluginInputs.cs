using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Extensibility;
using NexusPipeline.Platform.Storage;
using Xunit;

namespace NexusPipeline.StorageTests;

internal sealed class FastPluginInputs
{
    private readonly string _root;
    private readonly Member[] _members;
    internal byte[] ManifestBytes { get; }
    internal JsonObject Manifest { get; }

    internal FastPluginInputs(string extensionId)
    {
        var inventory = Environment.GetEnvironmentVariable("NEXUS_FAST_PLUGIN_ROOT") ??
            throw new IOException("NEXUS_FAST_PLUGIN_ROOT_required");
        using var index = JsonDocument.Parse(File.ReadAllBytes(PathGuard.Resolve(inventory, "index.json")));
        var data = index.RootElement;
        Assert.Equal("nexus.fast.plugins", data.GetProperty("format").GetString());
        Assert.Equal(SdkIdentity.Version, data.GetProperty("sdkVersion").GetString());
        Assert.Equal(SdkIdentity.ContractFingerprint, data.GetProperty("contractFingerprint").GetString());
        var plugin = Assert.Single(data.GetProperty("extensions").EnumerateArray(),
            entry => entry.GetProperty("extensionId").GetString() == extensionId);
        _root = PathGuard.Resolve(inventory, extensionId);
        _members = plugin.GetProperty("members").EnumerateArray()
            .Select(entry => new Member(entry.GetProperty("path").GetString()!, entry.GetProperty("sizeBytes").GetInt64(),
                entry.GetProperty("sha256").GetString()!)).ToArray();
        ManifestBytes = Read(Assert.Single(_members, member => member.Path == "manifest.json"));
        Manifest = JsonNode.Parse(ManifestBytes)!.AsObject();
    }

    internal void Populate(string directory)
    {
        foreach (var member in _members.Where(member => member.Path != "manifest.json"))
        {
            var destination = PathGuard.Resolve(directory, member.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllBytes(destination, Read(member));
        }
    }

    internal void VerifyUnchanged()
    {
        foreach (var member in _members) _ = Read(member);
    }

    private byte[] Read(Member member)
    {
        var bytes = File.ReadAllBytes(PathGuard.Resolve(_root, member.Path));
        Assert.Equal(member.Length, bytes.LongLength);
        Assert.Equal(member.Sha256, Convert.ToHexStringLower(SHA256.HashData(bytes)));
        return bytes;
    }

    private sealed record Member(string Path, long Length, string Sha256);
}
