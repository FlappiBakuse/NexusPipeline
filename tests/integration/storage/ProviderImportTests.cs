using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using System.Collections.Immutable;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Configuration;
using Xunit;
using Xunit.Abstractions;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ProviderImportTests(ITestOutputHelper output)
{
    [Fact]
    public async Task RunsMultipleProviderResourcesFromTransparentProfiles()
    {
        string[] resources = ["group-01", "group-02", "account-01", "charge-01"];
        await using var fixture = await ProviderRuntimeFixture.PrepareAsync("configuration", configuration: true,
            saveConfigurations: false, resourceIds: resources);
        var source = fixture.Source;
        var catalog = source.Definitions.Read();
        var binding = catalog.Bindings.Single(item => item.Id == source.OtherBinding);
        var script = catalog.Scripts.Single(item => item.Id == binding.ScriptId);
        var request = new ConfigurationImportRequest(Guid.NewGuid(), binding.Id, binding.Revision, script.Revision,
            resources.Select(resource => new ConfigurationImportResource(resource, 0)).ToImmutableArray());
        Assert.Equal(resources.Length, Service(fixture).Import("provider-import", request, DateTimeOffset.UtcNow, default, false, null, null).Items.Length);
        var profileRoot = new RuntimeLayout(source.Instance).Profiles;
        var upstream = script.ConfigurationPaths.Select(path =>
            Path.Combine(catalog.Roots.Single(item => item.Id == path.RootId).Path, path.RelativePath)).ToArray();
        const string original = "{\"original\":false}";
        foreach (var path in upstream) File.WriteAllText(path, original);
        fixture.Start();
        var receipt = await fixture.RunAsync();
        Assert.Equal(NexusPipeline.Core.Execution.RecoveryOutcome.Restored, receipt.Facts.Recovery);
        var revisions = new ConfigurationRevisionStore(source.Instance, source.Database, new());
        var paths = resources.Select((id, index) =>
        {
            Assert.Equal(original, File.ReadAllText(upstream[index]));
            var directory = Assert.Single(Directory.GetDirectories(profileRoot, RuntimeFileNames.EncodeResourceId(id), SearchOption.AllDirectories));
            var path = Path.Combine(directory, Path.GetFileName(upstream[index]));
            Assert.Contains("\"providerChanged\":true", File.ReadAllText(path));
            Assert.Equal(2, revisions.Read(new(binding.Id, id))?.Revision);
            return path;
        }).ToArray();
        Assert.Equal(resources.Length, paths.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        var latest = source.Definitions.Read();
        var rename = new AutomationChanges(latest.Revision, [], [script with { Name = "Renamed provider" }], [], [], [], [], []);
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "profile", rename), rename, DateTimeOffset.UtcNow);
        Assert.All(paths, path => Assert.True(File.Exists(path)));
        var before = File.ReadAllBytes(paths[0]);
        var modified = File.GetLastWriteTimeUtc(paths[0]);
        File.WriteAllBytes(paths[0], [0]);
        Assert.Equal("configuration_profile_changed", Assert.Throws<IOException>(() => revisions.Read(new(binding.Id, resources[0]))).Message);
        File.WriteAllBytes(paths[0], before);
        File.SetLastWriteTimeUtc(paths[0], modified);
        latest = source.Definitions.Read();
        var remove = new AutomationChanges(latest.Revision, [], [], [], [], [], [],
            [new(AutomationDefinitionKind.Binding, binding.Id, binding.Revision)]);
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "profile", remove), remove, DateTimeOffset.UtcNow);
        Assert.All(paths, path => Assert.False(File.Exists(path)));
    }

    [Fact]
    public async Task CapturesCurrentProvider()
    {
        await using var fixture = await ProviderRuntimeFixture.PrepareAsync("configuration", configuration: true, saveConfigurations: false);
        var source = fixture.Source;
        var overview = new ConfigurationOverviewReader(source.Instance, source.Database, source.Lease, new(), fixture.Registry);
        var (before, missingQueries) = ConfigurationOverviewTests.ObserveRevisionReads("provider-missing", () => overview.Read(source.OtherBinding), output);
        var resource = Assert.Single(before.Resources);
        Assert.Equal("provider-main", resource.ResourceId);
        Assert.False(resource.IsSaved);
        var original = File.ReadAllBytes(source.Configuration);
        var service = Service(fixture);
        var request = Request(before);
        var result = service.Import("provider-import", request, DateTimeOffset.UtcNow, default, false, null, null);
        var saved = Assert.Single(result.Items).Saved;
        Assert.Equal(ProviderConfigurationPolicy.Contract("provider-fixture", "main", new("provider-main", 0, 1)), saved.Contract);
        Assert.Equal(original, File.ReadAllBytes(source.Configuration));
        var profile = Assert.Single(Directory.GetDirectories(new RuntimeLayout(source.Instance).Profiles, "provider-main", SearchOption.AllDirectories));
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(profile, Path.GetFileName(source.Configuration))));
        var (current, savedQueries) = ConfigurationOverviewTests.ObserveRevisionReads("provider-saved", () => overview.Read(source.OtherBinding), output);
        var after = Assert.Single(current.Resources);
        Assert.True(after.IsSaved); Assert.Equal(1, after.Revision);
        Assert.Equal(FileObjectKind.File, after.Shape);
        Assert.Equal(1, after.FileCount);
        File.Delete(source.Configuration);
        await fixture.Scope.DisposeAsync();
        Assert.False(service.Import("provider-import", request, DateTimeOffset.UtcNow, default, false, null, null).IsNew);
        Assert.Throws<IOException>(() => overview.Read(source.OtherBinding));
        Assert.Equal(3, missingQueries);
        Assert.Equal(4, savedQueries);
    }

    [Fact(DisplayName = "A Provider Import Uses Its Saved Revision And Publishes Only Against The Current Revision")]
    public async Task RefreshesSavedProvider()
    {
        await using var fixture = await ProviderRuntimeFixture.PrepareAsync("configuration", configuration: true);
        var source = fixture.Source;
        var overview = new ConfigurationOverviewReader(source.Instance, source.Database, source.Lease, new(), fixture.Registry);
        var before = overview.Read(source.OtherBinding);
        var resource = Assert.Single(before.Resources);
        Assert.Equal(1, resource.Revision);
        var original = File.ReadAllBytes(source.Configuration);
        var request = Request(before) with { Resources = [new(resource.ResourceId, resource.Revision)] };
        var service = Service(fixture);
        var committed = service.Import("provider-import", request, DateTimeOffset.UtcNow, default, false, null, null);
        Assert.Equal(2, Assert.Single(committed.Items).Saved.Revision);
        Assert.Equal(original, File.ReadAllBytes(source.Configuration));
        Assert.Equal(2, Assert.Single(overview.Read(source.OtherBinding).Resources).Revision);
        Assert.Equal("configuration_revision_conflict", Assert.Throws<ConfigurationException>(() =>
            service.Import("provider-import", request with { OperationId = Guid.NewGuid() }, DateTimeOffset.UtcNow, default, false, null, null)).Message);
    }

    [Theory]
    [InlineData("resource")]
    [InlineData("coverage")]
    [InlineData("revoked")]
    [InlineData("revision")]
    [InlineData("contract")]
    public async Task RejectsUnboundImport(string reason)
    {
        await using var fixture = await ProviderRuntimeFixture.PrepareAsync("configuration", configuration: true,
            invalidContract: reason == "contract", saveConfigurations: reason == "contract");
        var source = fixture.Source;
        var catalog = source.Definitions.Read();
        var binding = catalog.Bindings.Single(item => item.Id == source.OtherBinding);
        var script = catalog.Scripts.Single(item => item.Id == source.OtherScriptId);
        var request = new ConfigurationImportRequest(Guid.NewGuid(), binding.Id, binding.Revision, script.Revision,
            [new(reason == "resource" ? "undeclared" : "provider-main", reason == "contract" ? 1 : 0)]);
        if (reason == "revision") request = request with { ExpectedScriptRevision = script.Revision + 1 };
        if (reason == "coverage")
        {
            var change = new AutomationChanges(catalog.Revision, [], [script with { ConfigurationPaths = [] }], [], [], [], [], []);
            source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "provider-import", change), change, DateTimeOffset.UtcNow);
            request = request with { ExpectedScriptRevision = script.Revision + 1 };
        }
        if (reason == "revoked") await fixture.Scope.DisposeAsync();
        var bytes = File.ReadAllBytes(source.Configuration);
        if (reason == "revoked") Assert.Throws<IOException>(() => Service(fixture).Import("provider-import", request, DateTimeOffset.UtcNow, default, false, null, null));
        else Assert.Throws<ConfigurationException>(() => Service(fixture).Import("provider-import", request, DateTimeOffset.UtcNow, default, false, null, null));
        Assert.Equal(0, fixture.Base.Count("configuration_batch_items"));
        Assert.Equal(bytes, File.ReadAllBytes(source.Configuration));
        var reader = new ConfigurationOverviewReader(source.Instance, source.Database, source.Lease, new(), fixture.Registry);
        if (reason == "revoked") Assert.Throws<IOException>(() => reader.Read(binding.Id));
        if (reason is "coverage" or "contract") Assert.Throws<ConfigurationException>(() => reader.Read(binding.Id));
    }

    [Theory]
    [InlineData(BatchPersistencePoint.Prepared)]
    [InlineData(BatchPersistencePoint.OperationAccepted)]
    [InlineData(BatchPersistencePoint.ItemPublished)]
    public async Task RejectsRevokedCommit(BatchPersistencePoint revokeAt)
    {
        await using var fixture = await ProviderRuntimeFixture.PrepareAsync("configuration", configuration: true, saveConfigurations: false);
        var source = fixture.Source;
        var before = new ConfigurationOverviewReader(source.Instance, source.Database, source.Lease, new(), fixture.Registry).Read(source.OtherBinding);
        var observer = new RevokeObserver(revokeAt, () => fixture.Scope.DisposeAsync().AsTask().GetAwaiter().GetResult());
        Assert.Throws<IOException>(() => Service(fixture, observer).Import("provider-import", Request(before), DateTimeOffset.UtcNow, default, false, null, null));
        Assert.Null(new ConfigurationRevisionStore(source.Instance, source.Database, new()).Read(new(source.OtherBinding, "provider-main")));
        Assert.Equal(0, fixture.Base.Count("configuration_batch_items"));
    }

    private sealed class RevokeObserver(BatchPersistencePoint revokeAt, Action revoke) : IBatchPersistenceObserver
    {
        public void Reached(BatchPersistencePoint point, Guid operationId, int resourceOrdinal)
        { if (point == revokeAt) revoke(); }
    }

    private static ConfigurationImportService Service(ProviderRuntimeFixture fixture, IBatchPersistenceObserver? observer = null) =>
        new(fixture.Source.Instance, fixture.Source.Database, new(), fixture.Source.Lease, fixture.Base.Resources, observer, fixture.Registry);

    private static ConfigurationImportRequest Request(ConfigurationOverview overview) =>
        new(Guid.NewGuid(), overview.BindingId, overview.BindingRevision, overview.ScriptRevision, [new("provider-main", 0)]);
}
