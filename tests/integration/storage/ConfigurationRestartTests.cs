using System.Net.Http.Json;
using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Automation;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage;
using Xunit;
using Xunit.Abstractions;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ConfigurationRestartTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ReadsImportedProfileAfterRestart()
    {
        var folder = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "configuration-restart-" + Guid.NewGuid().ToString("N"));
        var runtime = Path.Combine(folder, "runtime");
        var application = Path.Combine(folder, "host");
        Directory.CreateDirectory(folder);
        MaintenanceBinaryFixture.CopyBuild(application);
        output.WriteLine(folder);
        var changes = AutomationDefinitionSeed.Create(folder);
        var root = changes.Roots[0];
        var declaration = new AutomationPath(root.Id, "settings.json");
        var fixture = Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE")!;
        var image = ExecutionHookImages.Capture(fixture, runtime: true, inputs: null);
        var program = Path.GetFileName(fixture);
        foreach (var relative in image.RuntimeFiles.Select(item => item.RelativePath).Prepend(program))
        {
            var file = Path.Combine(root.Path, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.Copy(Path.Combine(Path.GetDirectoryName(fixture)!, relative), file);
        }
        var source = Path.Combine(root.Path, declaration.RelativePath);
        var marker = Path.Combine(folder, "checkpoint.txt");
        var script = changes.Scripts[0] with
        {
            Executable = new(root.Id, program), ConfigurationPaths = [declaration], UpdateConfigurationAtFinish = false,
            Arguments = ["process-output", "configuration-checkpoint", marker, source]
        };
        var binding = changes.Bindings[0] with { IsEnabled = true };
        changes = changes with { Scripts = [script], Bindings = changes.Bindings.SetItem(0, binding) };
        var resourceId = GenericConfigurationPolicy.ResourceId(declaration);
        var original = "{\"checkpoint\":1,\"selected\":true}\n"u8.ToArray();
        File.WriteAllBytes(source, original);
        var digest = Convert.ToHexStringLower(SHA256.HashData(original));
        var summary = $"/control/v1/configuration/bindings/{binding.Id:D}/resources";
        var download = $"/control/v1/configuration/generic/{binding.Id:D}/{resourceId}/original?revision=1&sourceSha256={digest}";
        Guid runId = default, attemptId = default;

        var state = await Launch(async (client, token) =>
        {
            var catalog = AutomationEdits.Apply(AutomationCatalog.Empty, changes);
            using var bundle = JsonDocument.Parse(new AutomationBundleCodec(new()).Encode(catalog, DateTimeOffset.UtcNow, null, null));
            object[] Rows(string field) => bundle.RootElement.GetProperty(field).EnumerateArray()
                .Select(value => (object)new { expectedRevision = 0, value }).ToArray();
            await Post(client, "/control/v1/automation/change", new
            {
                format = "nexus.control.automation-change", version = 1, operationId = Guid.NewGuid(), expectedCatalogRevision = 0,
                roots = new[] { new { root.Id, expectedRevision = 0, root.Name, kind = "script", root.Path } },
                scripts = Rows("scripts"), users = Rows("users"), bindings = Rows("bindings"), queues = Rows("queues"),
                schedules = Rows("schedules"), removed = Array.Empty<object>()
            }, token);
            await Post(client, "/control/v1/configuration/import", new
            {
                format = "nexus.control.configuration-import", version = 1, operationId = Guid.NewGuid(), bindingId = binding.Id,
                expectedBindingRevision = 1, expectedScriptRevision = 1,
                resources = new[] { new { resourceId, expectedRevision = 0 } }
            }, token);

            using var settings = JsonDocument.Parse(await client.GetStringAsync("/control/v1/settings/service", token));
            using var accepted = await client.PostAsJsonAsync($"/control/v1/execution/start/{Guid.NewGuid():D}", new
            {
                format = "nexus.control.execution-selection", version = 1, expectedCatalogRevision = 1,
                expectedSettingsRevision = settings.RootElement.GetProperty("revision").GetInt64(),
                target = new { kind = "binding", bindingId = binding.Id }
            }, RuntimeDocumentFile.Json, token);
            var body = await accepted.Content.ReadAsStringAsync(token);
            Assert.True(accepted.StatusCode == HttpStatusCode.Accepted, body);
            using var run = JsonDocument.Parse(body);
            runId = run.RootElement.GetProperty("runId").GetGuid();
            attemptId = run.RootElement.GetProperty("attemptId").GetGuid();
            while (true)
            {
                using var history = await client.GetAsync($"/control/v1/records/{runId:D}", token);
                if (history.StatusCode == HttpStatusCode.OK) break;
                Assert.Equal(HttpStatusCode.NotFound, history.StatusCode);
                await Task.Delay(100, token);
            }
            return await Read(client, token);
        });

        Assert.Equal(original, File.ReadAllBytes(source));
        Assert.Equal("1", File.ReadAllText(marker).Trim());
        File.WriteAllText(source, "{\"selected\":false}");
        Assert.Equal(state, await Launch(Read));
        var profile = Assert.Single(Directory.GetFiles(Path.Combine(runtime, "data", "profiles"), "settings.json", SearchOption.AllDirectories));
        Assert.Equal(original, File.ReadAllBytes(profile));

        async Task<(string Profile, string History)> Read(HttpClient client, CancellationToken token)
        {
            Assert.Equal(original, await client.GetByteArrayAsync(download, token));
            var text = await client.GetStringAsync(summary, token);
            using var document = JsonDocument.Parse(text);
            var item = Assert.Single(document.RootElement.GetProperty("resources").EnumerateArray());
            Assert.Equal(resourceId, item.GetProperty("resourceId").GetString());
            Assert.Equal(1, item.GetProperty("revision").GetInt64());
            Assert.True(item.GetProperty("isSaved").GetBoolean());
            var history = await client.GetStringAsync($"/control/v1/records/{runId:D}", token);
            using var record = JsonDocument.Parse(history);
            var final = record.RootElement.GetProperty("finalAttempt");
            Assert.Equal(attemptId, final.GetProperty("attemptId").GetGuid());
            Assert.Equal("completed", final.GetProperty("lifecycle").GetString(), ignoreCase: true);
            Assert.Equal("succeeded", final.GetProperty("business").GetString(), ignoreCase: true);
            return (text, history);
        }

        async Task<(string Profile, string History)> Launch(Func<HttpClient, CancellationToken, Task<(string Profile, string History)>> check)
        {
            using var console = new ConsoleHostFixture(Path.Combine(application, "NexusPipeline.exe"), runtime, 0, separateGroup: true);
            using var host = console.Process;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(95));
            try
            {
                var line = await console.Output.ReadLineAsync(timeout.Token);
                Assert.False(string.IsNullOrWhiteSpace(line), host.HasExited ? await console.Errors : null);
                using var ready = JsonDocument.Parse(line!);
                Assert.Equal("host.ready", ready.RootElement.GetProperty("kind").GetString());
                using var client = new HttpClient(new SocketsHttpHandler { UseProxy = false })
                    { BaseAddress = new(ready.RootElement.GetProperty("address").GetString()!) };
                var state = await check(client, timeout.Token);
                console.InterruptGroup();
                await host.WaitForExitAsync(timeout.Token);
                Assert.Equal(0, host.ExitCode);
                return state;
            }
            finally
            {
                if (!host.HasExited) host.Kill(entireProcessTree: true);
                await host.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                await File.AppendAllTextAsync(Path.Combine(folder, "host.stderr.log"), await console.Errors);
            }
        }
    }

    private static async Task Post(HttpClient client, string route, object request, CancellationToken token)
    {
        using var response = await client.PostAsJsonAsync(route, request, RuntimeDocumentFile.Json, token);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(token));
    }
}
