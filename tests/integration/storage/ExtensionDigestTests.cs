using System.Collections.Immutable;
using System.Diagnostics;
using System.Runtime.Versioning;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Extensions;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ExtensionDigestTests
{
    [Fact]
    public void RegistrySealSurvivesLocaleHashOrderAndPreferenceWrite()
    {
        using var fixture = new PayloadSourceFixture();
        var locales = Enumerable.Range(0, 12).ToImmutableDictionary(
            index => "x-fixture-" + index, index => new ExtensionLocaleText("Plugin " + index, "Game", "Summary"));
        var reversed = locales.Reverse().ToImmutableDictionary(pair => pair.Key, pair => pair.Value, new CollidingLocaleKeys());
        Assert.False(locales.Keys.SequenceEqual(reversed.Keys));
        var package = fixture.Source.Package!;
        var metadata = new ExtensionMetadata("x-fixture-0", "Plugin", "Game", "Summary", null, [], reversed, null, null);
        var instance = fixture.Package.Catalog.Instance;
        ExtensionReceiptFiles.SavePackage(instance, fixture.Package.Archive, package.Archive, CancellationToken.None);
        new ExtensionInstallRegistry(instance).Record(fixture.Source with
        {
            Package = package with { Entry = package.Entry with { Metadata = metadata } }
        }, installed: true);
        var registry = new ExtensionInstallRegistry(instance);
        var installed = Assert.Single(registry.Read());
        Assert.Equal(metadata, installed.Package.Entry.Metadata);
        Assert.False(installed.Enabled);
        registry.RecordPreferences([new(installed.ExtensionId, false)], [new(installed.ExtensionId, true)]);
        Assert.True(Assert.Single(new ExtensionInstallRegistry(instance).Read()).Enabled);
    }

    private sealed class CollidingLocaleKeys : IEqualityComparer<string>
    {
        public bool Equals(string? left, string? right) => StringComparer.Ordinal.Equals(left, right);
        public int GetHashCode(string value) => 0;
    }

    [Fact]
    public async Task BindsAcrossProcesses()
    {
        using var fixture = new PayloadSourceFixture();
        var locales = new Dictionary<string, ExtensionLocaleText>
        {
            ["zh-CN"] = new("本地化插件", "游戏", "摘要"), ["en-US"] = new("Localized plugin", "Game", "Summary")
        }.ToImmutableDictionary(StringComparer.Ordinal);
        var metadata = new ExtensionMetadata("zh-CN", "本地化插件", "游戏", "摘要", "Owner", [], locales, null, null);
        var request = ExtensionApplyRequest.FromSource(fixture.Source);
        request = request with { Candidate = request.Candidate! with { Metadata = metadata } };
        var operation = Guid.Parse("a1234567-89ab-4cde-8123-456789abcdef");
        var expected = request.Identity(operation, "digest-subject").RequestDigest;
        var input = Path.Combine(fixture.Package.Root, "digest-input.json");
        File.WriteAllBytes(input, BoundedJson.Serialize(request, null));
        for (var index = 0; index < 4; index++)
        {
            var report = Path.Combine(fixture.Package.Root, $"digest-{index}.txt");
            var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("NEXUS_PROCESS_FIXTURE_EXE")!)
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var argument in new[] { "process-output", "extension-request-digest", input, report }) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
            finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); } }
            Assert.Equal(0, process.ExitCode);
            Assert.Equal(expected, File.ReadAllText(report));
        }
        var changed = request with { Candidate = request.Candidate with { Metadata = metadata with
            { Locales = locales.SetItem("en-US", locales["en-US"] with { Summary = "Changed" }) } } };
        Assert.NotEqual(expected, changed.Identity(operation, "digest-subject").RequestDigest);
    }
}
