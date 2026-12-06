using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using NexusPipeline.Core.Automation;
using NexusPipeline.Host.Control.Automation;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Storage;
using Xunit;

namespace NexusPipeline.StorageTests;

public sealed class EmulatorCatalogStorageTests
{
    [Fact]
    public async Task PublishesAndReordersCatalogAndReturnsReferencingScripts()
    {
        using var fixture = new ExecutionAdmissionFixture();
        var source = fixture.Source;
        var catalog = source.Definitions.Read();
        var first = new EmulatorGroup(Guid.NewGuid(), 0, EmulatorVendor.Adb, "First", "", 0);
        var second = new EmulatorGroup(Guid.NewGuid(), 0, EmulatorVendor.Adb, "Second", "", 1);
        var a = new ManagedEmulatorInstance(Guid.NewGuid(), first.Id, 0, "Local", "", 0, new(Endpoint: "127.0.0.1:5555"));
        var b = new ManagedEmulatorInstance(Guid.NewGuid(), first.Id, 0, "Remote", "", 1, new(Endpoint: "192.0.2.41:5555"));
        var original = catalog.Scripts.Single(value => value.Id == source.ScriptId);
        var script = original with { Target = new(AutomationTargetKind.Android, true, 0, true, null, new(a.Id, 15)) };
        var bundleCodec = new AutomationBundleCodec(new());
        using var sourceBundle = JsonDocument.Parse(bundleCodec.Encode(catalog with
        {
            Scripts = catalog.Scripts.Replace(original, script),
            EmulatorGroups = [first with { Revision = 1 }, second with { Revision = 1 }],
            EmulatorInstances = [a with { Revision = 1 }, b with { Revision = 1 }]
        }, DateTimeOffset.UtcNow, null, null));
        var scriptWire = sourceBundle.RootElement.GetProperty("scripts").EnumerateArray()
            .Single(row => row.GetProperty("id").GetGuid() == script.Id);
        var service = new AutomationDefinitionService(source.Instance, new(), source.Database, source.Lease,
            fixture.Resources, fixture.Index, source.PayloadRoots);
        var auth = new ControlAuthentication(source.Instance.InstanceId, false, null, source.Settings.Read, null!, TimeProvider.System, null, default);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.Use(ControlExceptionBoundary.InvokeAsync);
        app.Use(auth.InvokeAsync);
        new AutomationControl(auth, new(service, bundleCodec), new(new()), null!, null).Map(app);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new(address) };
        using var initial = await Change(catalog.Revision, [new { expectedRevision = script.Revision, value = scriptWire }],
            new[] { first, second }.Select(value => new { expectedRevision = 0, value = EmulatorCatalogCodec.Write(value) }).ToArray(),
            new[] { a, b }.Select(value => new { expectedRevision = 0, value = EmulatorCatalogCodec.Write(value) }).ToArray(), []);
        initial.EnsureSuccessStatusCode();
        var revision = catalog.Revision + 1;
        await Reorder(revision++, "emulatorGroup", null, [second.Id, first.Id]);
        await Reorder(revision++, "emulatorInstance", first.Id, [b.Id, a.Id]);
        using var list = JsonDocument.Parse(await http.GetByteArrayAsync("/control/v1/automation"));
        Assert.Equal(new[] { second.Id, first.Id }, list.RootElement.GetProperty("emulatorGroups").EnumerateArray().Select(value => value.GetProperty("id").GetGuid()));
        Assert.Equal(new[] { b.Id, a.Id }, list.RootElement.GetProperty("emulatorInstances").EnumerateArray().Select(value => value.GetProperty("id").GetGuid()));
        var path = Path.Combine(new RuntimeLayout(source.Instance).Config, "emulators.json");
        var bytes = await File.ReadAllBytesAsync(path);
        foreach (var (kind, id) in new[] { ("emulatorGroup", first.Id), ("emulatorInstance", a.Id) })
        {
            using var conflict = await Change(revision, [], [], [], [new { kind, id, expectedRevision = 2 }]);
            Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
            using var error = JsonDocument.Parse(await conflict.Content.ReadAsByteArrayAsync());
            Assert.Equal("emulator_in_use", error.RootElement.GetProperty("code").GetString());
            var reference = Assert.Single(error.RootElement.GetProperty("referencingScripts").EnumerateArray());
            Assert.Equal(script.Id, reference.GetProperty("id").GetGuid());
            Assert.Equal(script.Name, reference.GetProperty("name").GetString());
        }
        Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        Assert.Equal(revision, source.Definitions.ReadRevision());

        async Task<HttpResponseMessage> Change(long expected, object[] scripts, object[] groups, object[] instances, object[] removed) =>
            await http.PostAsJsonAsync("/control/v1/automation/change", new
            {
                format = "nexus.control.automation-change", version = 1, operationId = Guid.NewGuid(), expectedCatalogRevision = expected,
                scripts, emulatorGroups = groups, emulatorInstances = instances, removed, roots = Array.Empty<object>(),
                users = Array.Empty<object>(), bindings = Array.Empty<object>(), queues = Array.Empty<object>(), schedules = Array.Empty<object>()
            });

        async Task Reorder(long expected, string kind, Guid? groupId, Guid[] ids)
        {
            var body = new System.Text.Json.Nodes.JsonObject { ["format"] = "nexus.control.automation-reorder", ["version"] = 1,
                ["operationId"] = Guid.NewGuid(), ["expectedCatalogRevision"] = expected, ["kind"] = kind,
                ["ids"] = JsonSerializer.SerializeToNode(ids) };
            if (groupId.HasValue) body["groupId"] = groupId.Value;
            using var response = await http.PostAsJsonAsync("/control/v1/automation/reorder", body);
            response.EnsureSuccessStatusCode();
        }
    }
}
