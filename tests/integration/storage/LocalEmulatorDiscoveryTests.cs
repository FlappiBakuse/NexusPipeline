using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Extensibility;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Execution;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using NexusPipeline.Host.Control.Http;
using NexusPipeline.Platform.Emulation;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class LocalEmulatorDiscoveryTests
{
    [Fact]
    public async Task DiscoversInstalledEmulatorsThroughHost()
    {

        var report = Environment.GetEnvironmentVariable("NEXUS_TEST_LOCAL_EMULATOR_REPORT") ?? throw new IOException("local_discovery_report_required");
        var provider = Environment.GetEnvironmentVariable("NEXUS_TEST_EMULATOR_PROVIDER") ?? throw new IOException("local_emulator_provider_required");
        var assembly = Path.GetFileName(provider);
        var manifest = new JsonObject
        {
            ["format"] = "nexus.extension.manifest", ["version"] = 1, ["extensionId"] = "emulator-support",
            ["artifactName"] = "EmulatorSupport", ["displayName"] = "EmulatorSupport",
            ["packageVersion"] = "0.5.0", ["minHostVersion"] = "0.18.0", ["kind"] = "managed-code",
            ["sdkVersion"] = SdkIdentity.Version, ["contractFingerprint"] = SdkIdentity.ContractFingerprint,
            ["capabilities"] = new JsonArray("emulator.provide"), ["permissions"] = new JsonObject(),
            ["managed"] = new JsonObject { ["entryAssembly"] = assembly, ["entryType"] = "NexusPipeline.Extensions.EmulatorSupport.EmulatorExtension",
                ["emulators"] = new JsonArray("vendors") }
        };
        using var catalog = new ExtensionCatalogFixture();
        using var fixture = new InstallRuntimeFixture(managedMode: "emulator", originalManifest: manifest,
            managedPayloadEdit: directory => File.Copy(provider, Path.Combine(directory, assembly)), catalog: catalog);
        await fixture.Session().ApplyAsync(fixture.Prepared, default);
        fixture.Prepared.Dispose();
        fixture.Verified.Dispose();
        fixture.Root.Dispose();
        using var service = new EmulatorTargetService(catalog.Instance, catalog.Database, new(), catalog.Lease,
            catalog.Resources, fixture.Roots, fixture.Activator, null, null, null);
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(System.Net.IPAddress.Loopback, 0));
        await using var app = builder.Build();
        var settings = new NexusPipeline.Platform.Settings.HostSettingsStore(catalog.Database);
        var authority = new ControlAuthentication(catalog.Instance.InstanceId, false, null, settings.Read, null!, TimeProvider.System, null, default);
        app.Use(ControlExceptionBoundary.InvokeAsync);
        app.Use(authority.InvokeAsync);
        new EmulatorControl(authority, service, new()).Map(app);
        try
        {
            await app.StartAsync();
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
            using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false }) { BaseAddress = new(address) };
            using var body = new StringContent("""{"format":"nexus.control.emulator-discover","version":1}""",
                System.Text.Encoding.UTF8, "application/json");
            using var response = await client.PostAsync("/control/v1/automation/emulators/discover", body);
            var bytes = await response.Content.ReadAsByteArrayAsync();
            await File.WriteAllBytesAsync(report, bytes);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(bytes);
            var vendors = document.RootElement.GetProperty("vendors").EnumerateArray().ToArray();
            var mumu = Require("mumu", "0", 16384);
            Require("mumu", "61", 17316);
            Require("ldplayer", "0", 5555);
            Require("bluestacks", "Baklava64_u1", 6610);
            var seed = AutomationDefinitionSeed.Create(Path.Combine(Path.GetDirectoryName(catalog.Instance.RuntimeRoot)!, "preview-source"));
            var group = new EmulatorGroup(Guid.NewGuid(), 0, EmulatorVendor.Mumu, "MuMu", "", 0);
            var source = mumu.GetProperty("identification");
            var identity = source.Deserialize<EmulatorIdentification>(new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            var emulator = new ManagedEmulatorInstance(Guid.NewGuid(), group.Id, 0, "MuMu 0", "", 0, identity);
            var definitions = seed with
            {
                Roots = [seed.Roots[0] with { Path = Path.GetFullPath(seed.Roots[0].Path) }],
                Scripts = [seed.Scripts[0] with { Limits = new(1, 30, 120),
                    Target = new(AutomationTargetKind.Android, true, 0, true, null, new(emulator.Id, 3)) }],
                Bindings = [seed.Bindings[0] with { IsEnabled = true }, seed.Bindings[1]],
                EmulatorGroups = [group], EmulatorInstances = [emulator]
            };
            var store = new AutomationDefinitionStore(catalog.Database);
            store.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "local-discovery-test", definitions), definitions, DateTimeOffset.UtcNow);
            var planBuilder = new ExecutionPlanBuilder(catalog.Instance, catalog.Database, new(), catalog.Lease, new(5, 6, 7), null);
            planBuilder.ConfigureEmulators(service);
            foreach (var target in new NexusPipeline.Core.Execution.ExecutionTarget[] { new BindingTarget(seed.Bindings[0].Id), new QueueTarget(seed.Queues[0].Id) })
            {
                using var draft = planBuilder.Prepare(new(target, store.ReadRevision(), settings.Read().Revision), DateTimeOffset.UtcNow);
                var plan = draft.ReadPlan();
                Assert.True(plan is not null, string.Join(", ", draft.Explanation.Items.Select(item => item.ReasonCode)));
                var android = Assert.Single(plan.ReadWire().Steps).Target!.Android!;
                Assert.Equal(emulator.Id.ToString("D"), android.EmulatorInstanceId);
                Assert.Equal("127.0.0.1:16384", android.Endpoint);
                Assert.Equal(new[] { "control", "-v", "0", "launch" }, android.Emulator!.Launch!.Arguments);
                Assert.Equal(new[] { "control", "-v", "0", "shutdown" }, android.Emulator.Quit!.Arguments);
            }

            JsonElement Require(string vendor, string selector, int port)
            {
                var group = Assert.Single(vendors, value => value.GetProperty("vendor").GetString() == vendor);
                var instance = Assert.Single(group.GetProperty("instances").EnumerateArray(),
                    value => value.GetProperty("identification").GetProperty("nativeSelector").GetString() == selector);
                Assert.Equal(port, instance.GetProperty("port").GetInt32());
                return instance;
            }
        }
        finally { await fixture.Activator.StopAllAsync(TimeSpan.FromSeconds(10)); }
    }
}
