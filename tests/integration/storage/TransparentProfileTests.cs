using NexusPipeline.Platform.Composition;
using System.Runtime.Versioning;
using System.Collections.Immutable;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Automation;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class TransparentProfileTests
{
    [Fact]
    public void ImportsCaseDistinctAdapterResources()
    {
        using var fixture = new ExecutionAdmissionFixture(specialized: true, saved: false);
        var source = fixture.Source;
        var catalog = source.Definitions.Read();
        var binding = catalog.Bindings.Single(item => item.Id == source.BindingA);
        var script = catalog.Scripts.Single(item => item.Id == binding.ScriptId);
        var first = Assert.Single(script.ConfigurationPaths);
        var root = catalog.Roots.Single(item => item.Id == first.RootId);
        string[] resourceIds = ["group:01", "Group:01", "account:01", "charge:01"];
        var filenames = new[] { first.RelativePath, "group.json", "account.json", "charge.json" };
        for (var index = 0; index < filenames.Length; index++)
            File.WriteAllText(Path.Combine(root.Path, filenames[index]), $"{{\"value\":{index}}}");
        var change = new AutomationChanges(catalog.Revision, [], [script with
        {
            ConfigurationPaths = filenames.Select(name => new AutomationPath(root.Id, name)).ToImmutableArray(),
            AdapterResources = resourceIds.Select((id, index) =>
                new AutomationAdapterResource(id, index, "", 1, ConfigurationSyntax.Json, new([], [], []))).ToImmutableArray()
        }], [], [], [], [], []);
        source.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "profile", change), change, DateTimeOffset.UtcNow);
        script = source.Definitions.Read().Scripts.Single(item => item.Id == binding.ScriptId);
        var import = new ConfigurationImportService(source.Instance, source.Database, new(), source.Lease, fixture.Resources, null);
        var request = new ConfigurationImportRequest(Guid.NewGuid(), binding.Id, binding.Revision, script.Revision,
            resourceIds.Select(id => new ConfigurationImportResource(id, 0)).ToImmutableArray());
        Assert.Equal(resourceIds.Length, import.Import("profile", request, DateTimeOffset.UtcNow, default, false, null, null).Items.Length);
        var snapshots = new ProfileSnapshotService.Revisions(source.Instance, source.Database, new());
        var account = source.Definitions.Read().Users.Single(item => item.Id == binding.UserId);
        var directory = Path.Combine(new RuntimeLayout(source.Instance).Profiles,
            RuntimeFileNames.ProfileDirectory(account.Name, account.Id), RuntimeFileNames.ProfileDirectory(script.Name, script.Id));
        for (var index = 0; index < filenames.Length; index++)
        {
            var saved = snapshots.Read(new(binding.Id, resourceIds[index]))!;
            var location = Assert.Single(Directory.GetDirectories(directory, RuntimeFileNames.EncodeResourceId(resourceIds[index]), SearchOption.AllDirectories));
            Assert.Equal($"\"value\":{index}", File.ReadAllText(Path.Combine(location, Path.GetFileName(filenames[index]))).Trim('{', '}'));
            using var content = snapshots.OpenCurrentFile(saved, Assert.Single(saved.Tree.Entries));
            using var reader = new StreamReader(content);
            Assert.Equal($"{{\"value\":{index}}}", reader.ReadToEnd());
        }
    }

    [Theory]
    [InlineData("group:01", "group%3A01")]
    [InlineData("account:01", "account%3A01")]
    [InlineData("charge:01", "charge%3A01")]
    [InlineData("Group:01", "%47roup%3A01")]
    [InlineData("%41", "%2541")]
    [InlineData("con.json", "%63on.json")]
    [InlineData("..", ".%2E")]
    public void ResourceNamesRoundTrip(string resourceId, string expected)
    {
        var encoded = RuntimeFileNames.EncodeResourceId(resourceId);
        Assert.Equal(expected, encoded);
        Assert.Equal(resourceId, RuntimeFileNames.DecodeResourceId(encoded));
    }

    [Fact]
    public void LongUnicodeResourceNamesStayInOneWindowsComponent()
    {
        var resourceId = new string('龍', 120);
        var encoded = RuntimeFileNames.EncodeResourceId(resourceId);
        Assert.InRange(encoded.Length, 1, 255);
        Assert.Equal(resourceId, RuntimeFileNames.DecodeResourceId(encoded));
        Assert.False(StringComparer.OrdinalIgnoreCase.Equals(RuntimeFileNames.EncodeResourceId("Group:01"),
            RuntimeFileNames.EncodeResourceId("group:01")));
    }

    [Fact]
    public void KeepsTheUpstreamFileAcrossRenamesAndRemovesItWithTheBinding()
    {
        using var fixture = new PlanBuilderFixture();
        var catalog = fixture.Definitions.Read();
        var account = catalog.Users.Single(item => item.Id == fixture.UserA);
        var script = catalog.Scripts.Single(item => item.Id == fixture.ScriptId);
        var address = new NexusPipeline.Core.Configuration.ConfigurationAddress(fixture.BindingA,
            GenericConfigurationPolicy.ResourceId(Assert.Single(script.ConfigurationPaths)));
        var revisions = new ProfileSnapshotService.Revisions(fixture.Instance, fixture.Database, new());
        var revision = Assert.IsType<NexusPipeline.Core.Configuration.ConfigurationRevision>(revisions.Read(address));
        var profile = Path.Combine(fixture.Instance.RuntimeRoot, "data", "profiles");
        var accountDirectory = Path.Combine(profile, RuntimeFileNames.ProfileDirectory(account.Name, account.Id));
        var upstream = Assert.Single(Directory.GetFiles(accountDirectory, "settings.json", SearchOption.AllDirectories));
        Assert.Equal(File.ReadAllBytes(fixture.Configuration), File.ReadAllBytes(upstream));
        var stored = revisions.ReadStored(address)!;
        using var connection = fixture.Database.Open();
        using var hide = DatabaseConnections.Command(connection, null, "DELETE FROM runtime_payloads WHERE reference=$0 RETURNING bytes;",
            stored.Manifest.RelativePath);
        var hidden = Assert.IsType<byte[]>(hide.ExecuteScalar());
        try
        {
            var current = revisions.Read(address)!;
            using var stream = revisions.OpenCurrentFile(current, Assert.Single(current.Tree.Entries));
            using var buffer = new MemoryStream();
            stream.CopyTo(buffer);
            Assert.Equal(File.ReadAllBytes(upstream), buffer.ToArray());
        }
        finally { Assert.Equal(stored.Manifest, new RuntimePayloadStore(fixture.Instance, new()).PersistPlan(hidden)); }

        var rename = new AutomationChanges(catalog.Revision, [], [script with { Name = "Renamed script" }],
            [account with { Name = "Renamed account" }], [], [], [], []);
        fixture.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "profile", rename), rename, PlanBuilderFixture.CreatedAt);
        Assert.Equal(revision.Revision, revisions.Read(address)?.Revision);
        Assert.Equal(File.ReadAllBytes(fixture.Configuration), File.ReadAllBytes(upstream));

        var before = File.ReadAllText(upstream);
        var time = File.GetLastWriteTimeUtc(upstream);
        var changed = before.Replace("true", "null", StringComparison.Ordinal);
        File.WriteAllText(upstream, changed);
        File.SetLastWriteTimeUtc(upstream, time);
        Assert.Equal("configuration_profile_changed", Assert.Throws<IOException>(() => revisions.Read(address)).Message);
        Assert.Equal(changed, File.ReadAllText(upstream));
        File.WriteAllText(upstream, before);
        File.SetLastWriteTimeUtc(upstream, time);

        catalog = fixture.Definitions.Read();
        var binding = catalog.Bindings.Single(item => item.Id == fixture.BindingA);
        var remove = new AutomationChanges(catalog.Revision, [], [], [], [], [], [],
            [new(AutomationDefinitionKind.Binding, binding.Id, binding.Revision)]);
        fixture.Definitions.Commit(AutomationDefinitionStore.Identity(Guid.NewGuid(), "profile", remove), remove, PlanBuilderFixture.CreatedAt);
        Assert.False(File.Exists(upstream));
    }
}
