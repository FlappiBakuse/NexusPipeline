using System.Text;
using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Extensibility;
using NexusPipeline.Extensibility.Protocol;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Maintenance;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Serialization.Protocol;
using Xunit;

namespace NexusPipeline.ContractTests;

public sealed class ContractBoundaryTests
{
    private static readonly ContractReader Reader = new();

    [Theory]
    [InlineData("", true)]
    [InlineData(",\"extensionId\":\"example-managed\"", false)]
    [InlineData(",\"providerId\":\"current-task\"", false)]
    public void MediaGrantBindsOnlyRunAndAttempt(string extra, bool valid)
    {
        var run = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        var bytes = Encoding.UTF8.GetBytes(
            $"{{\"format\":\"nexus.control.media-grant\",\"version\":1,\"runId\":\"{run:D}\",\"attemptId\":\"{attempt:D}\"{extra}}}");
        MediaGrantBody Read() => ControlRequestJson.Read(bytes, ControlRequestJson.Default.MediaGrantBody).Validate();
        if (!valid) Assert.Throws<JsonException>(Read);
        else
        {
            var grant = Read();
            Assert.Equal(run.ToString("D"), grant.RunId);
            Assert.Equal(attempt.ToString("D"), grant.AttemptId);
        }
    }

    [Theory]
    [InlineData("\"kind\":\"script\",\"scriptId\":\"1b30ed84-9c99-4a6a-b485-6ab019117381\"", true)]
    [InlineData("\"kind\":\"script\"", false)]
    [InlineData("\"kind\":\"script\",\"scriptId\":null", false)]
    [InlineData("\"kind\":\"script\",\"scriptId\":\"1b30ed84-9c99-4a6a-b485-6ab019117381\",\"queueId\":null", false)]
    [InlineData("\"kind\":\"queue\",\"kind\":\"script\",\"scriptId\":\"1b30ed84-9c99-4a6a-b485-6ab019117381\"", false)]
    [InlineData("\"kind\":\"script\",\"scriptId\":\"1b30ed84-9c99-4a6a-b485-6ab019117381\",\"unexpected\":false", false)]
    public void ValidatesGeneratedExecutionSelection(string target, bool valid)
    {
        var bytes = Encoding.UTF8.GetBytes("{\"format\":\"nexus.control.execution-selection\",\"version\":1," +
            "\"expectedCatalogRevision\":2,\"expectedSettingsRevision\":3,\"target\":{" + target + "}}");
        ExecutionSelectionRequest Read() => ControlRequestJson.Read(bytes, ControlRequestJson.Default.ExecutionSelectionBody).Validate();
        if (!valid) Assert.Throws<JsonException>(Read);
        else
        {
            var result = Read();
            Assert.IsType<ScriptTarget>(result.Target);
            Assert.Equal(2, result.ExpectedCatalogRevision);
            Assert.Equal(3, result.ExpectedSettingsRevision);
        }
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1023, 0)]
    [InlineData(1024, 1)]
    [InlineData(65536, 0)]
    public void ValidatesGeneratedServicePorts(int port, int valid)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            format = "nexus.control.service-settings", version = 1, operationId = Guid.NewGuid(),
            expectedRevision = 0,
            service = new { webPort = port, allowRemoteAccess = false, mcpEnabled = true, mcpWriteEnabled = false, mcpPort = 58732 }
        });
        var request = ControlRequestJson.Read(bytes, ControlRequestJson.Default.ControlServiceSettings);
        if (valid == 0) Assert.Throws<JsonException>(() => request.Validate());
        else Assert.Equal(port, request.Validate().Service.WebPort);
    }

    [Fact]
    public void ReadsSourceValues()
    {
        var label = string.Concat(Enumerable.Repeat("中文任务说明", 4000));
        var input = Encoding.UTF8.GetBytes("{/* source */\"label\":\"" + label + "\",\"quoted\":\"\\\"\\\\\\n\",}");
        var result = StrictJson.ReadSource(input);
        using var parsed = JsonDocument.Parse(result);
        Assert.Equal(label, parsed.RootElement.GetProperty("label").GetString());
        Assert.Equal("\"\\\n", parsed.RootElement.GetProperty("quoted").GetString());
        Assert.Throws<JsonException>(() => StrictJson.ReadSource("{\"a\":1,\"\\u0061\":2}"u8.ToArray()));
        Assert.Throws<JsonException>(() => StrictJson.ReadSource("{\"a\":1e999}"u8.ToArray()));
    }

    [Theory]
    [InlineData("managed-manifest.json", true)]
    [InlineData("specialized-manifest.json", true)]
    [InlineData("negative-legacy-manifest.json", false)]
    [InlineData("negative-specialized-frontend.json", false)]
    [InlineData("negative-sdk-version.json", false)]
    public void AdmitsCurrentExtensionManifests(string file, bool accepted)
    {
        var bytes = ReadManifestExample(file);
        var before = bytes.ToArray();
        ExtensionManifest Read() => new ExtensionManifestAdmission(Reader).ReadLocal(bytes);
        if (accepted) Assert.Equal(1, Read().Version);
        else Assert.Throws<JsonException>(Read);
        Assert.Equal(before, bytes);
    }

    [Fact(DisplayName = "The Manifest Reader Preserves The Declared Managed Extension Identity And Entry")]
    public void ReadsManagedManifest()
    {
        var input = ReadManifestExample("managed-manifest.json");
        var message = new ExtensionManifestAdmission(Reader).ReadCurrent(input, "example-managed");
        Assert.Equal("0.1.0", message.SdkVersion);
        Assert.Equal(1, message.Version);
        Assert.Equal("example-managed", message.ExtensionId);
        Assert.Equal("lib/NexusPipeline.Extensions.ExampleManaged.dll", message.Managed!.EntryAssembly);
    }

    [Theory(DisplayName = "Ambiguous Or Non Finite Json Fails At The Input Boundary")]
    [InlineData("{\"outer\":{\"value\":1,\"value\":2}}")]
    [InlineData("{\"value\":1e999}")]
    [InlineData("{\"value\":NaN}")]
    [InlineData("{\"value\":1,}")]
    [InlineData("{/*comment*/\"value\":1}")]
    [InlineData("{\"a\":1,\"\\u0061\":2}")]
    public void RejectsAmbiguousJson(string json)
    {
        Assert.Throws<JsonException>(() => StrictJson.Parse(Encoding.UTF8.GetBytes(json)));
    }

    [Fact(DisplayName = "Oversize And Deep Inputs Fail With Their Original Bytes Preserved")]
    public void BoundsInputBytes()
    {
        var oversize = new byte[2097153];
        Array.Fill(oversize, (byte)' ');
        "{}"u8.CopyTo(oversize);
        var original = oversize.ToArray();
        using (var boundary = StrictJson.Parse(oversize.AsMemory(0, 2097152)))
            Assert.Equal(JsonValueKind.Object, boundary.RootElement.ValueKind);
        Assert.Equal("invalid_json_size", Assert.Throws<JsonException>(() => StrictJson.Parse(oversize)).Message);
        Assert.Equal(original, oversize);
        var deep = Encoding.UTF8.GetBytes(new string('[', 65) + "0" + new string(']', 65));
        var before = deep.ToArray();
        Assert.Throws<JsonException>(() => StrictJson.Parse(deep));
        Assert.Equal(before, deep);
    }

    [Fact]
    public void ReadsStoreEvidence()
    {
        var pointer = ExtensionCatalogVerifier.ReadPointer(Reader, ReadExample("store-pointer.json"));
        var catalog = ExtensionCatalogVerifier.ValidateCatalog(Reader.Read<StoreCatalog>(ReadExample("store-catalog.json")), out _);
        var signature = ExtensionCatalogVerifier.ReadSignature(Reader, ReadExample("detached-signature.json"));
        Assert.Equal(pointer.GenerationId, catalog.GenerationId);
        Assert.Equal("example-managed", Assert.Single(catalog.Entries).ExtensionId);
        Assert.Equal("fixture-never-production", signature.KeyId);
    }

    [Theory]
    [InlineData("store-pointer.json", "generationId", "not-a-uuid")]
    [InlineData("store-pointer.json", "catalogUrl", "https://")]
    [InlineData("store-catalog.json", "publishedAt", "2026-02-30T00:00:00Z")]
    [InlineData("detached-signature.json", "format", "legacy.signature")]
    public void RejectsMalformedStoreEvidence(string file, string field, string value)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(ReadExample(file))!;
        node[field] = value;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(node);
        Assert.Throws<JsonException>(() =>
        {
            _ = file switch
            {
                "store-pointer.json" => (object)ExtensionCatalogVerifier.ReadPointer(Reader, bytes),
                "store-catalog.json" => ExtensionCatalogVerifier.ValidateCatalog(Reader.Read<StoreCatalog>(bytes), out _),
                _ => ExtensionCatalogVerifier.ReadSignature(Reader, bytes)
            };
        });
    }

    [Fact]
    public void RejectsUnknownUpdateFeedMembers()
    {
        var original = ReadExample("update-feed.json");
        var reader = new UpdateFeedCodec();
        _ = reader.Read(original, HostUpdateChannel.Stable);
        var node = System.Text.Json.Nodes.JsonNode.Parse(original)!;
        node["legacy"] = true;
        Assert.Throws<JsonException>(() => reader.Read(JsonSerializer.SerializeToUtf8Bytes(node), HostUpdateChannel.Stable));
    }

    [Theory]
    [InlineData("discover", true)]
    [InlineData("observe", false)]
    [InlineData("version", false)]
    [InlineData("missing-tasks", false)]
    [InlineData("unknown-member", false)]
    [InlineData("duplicate", false)]
    public void ValidatesAdapterDiscoveryResponses(string caseName, bool valid)
    {
        var operation = Guid.NewGuid();
        var node = new System.Text.Json.Nodes.JsonObject
        {
            ["format"] = "nexus.task.adapter", ["version"] = caseName == "version" ? 2 : 1,
            ["direction"] = "response", ["phase"] = caseName == "observe" ? "observe" : "discover",
            ["operationId"] = operation.ToString("D"), ["extensionId"] = "fixture"
        };
        if (caseName != "missing-tasks") node["tasks"] = new System.Text.Json.Nodes.JsonArray();
        if (caseName == "unknown-member") node["unexpected"] = true;
        var json = node.ToJsonString();
        if (caseName == "duplicate") json = json[..^1] + ",\"version\":1}";
        TaskAdapter Read() => new TaskMessageReader(Reader).ReadResponse(Encoding.UTF8.GetBytes(json),
            new("fixture", operation, "discover", null, null, null));
        if (valid) Assert.Empty(Read().Tasks!);
        else Assert.Throws<JsonException>(Read);
    }

    private static byte[] ReadExample(string name)
    {
        using var stream = typeof(ContractBoundaryTests).Assembly.GetManifestResourceStream("Examples." + name)!;
        using var memory = new MemoryStream();
        stream.CopyTo(memory);
        return memory.ToArray();
    }

    private static byte[] ReadManifestExample(string name)
    {
        var manifest = System.Text.Json.Nodes.JsonNode.Parse(ReadExample(name))!.AsObject();
        if (manifest.ContainsKey("contractFingerprint"))
            manifest["contractFingerprint"] = SdkIdentity.ContractFingerprint;
        return JsonSerializer.SerializeToUtf8Bytes(manifest);
    }
}
