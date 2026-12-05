using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Execution;
using NexusPipeline.Core.Records;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ImageSchemaTests
{
    [Fact(DisplayName = "Current Image Catalog Reopens Under Its Owner And Preserves Original Pixels")]
    public async Task ReadsCurrentImages()
    {
        var fixture = new PcStageFixture(hooks: false, nativeWindow: true);
        RuntimeInstance instance = null!; string root = null!;
        ImageCatalogItem original = null!;
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
            instance = fixture.Source.Instance; root = fixture.Source.Root;
            new ImageCatalogProjection(instance, fixture.Source.Database, new(), fixture.Source.Lease).OnCommitted(receipt);
            original = Assert.Single(new ImageCatalogReader(instance, fixture.Source.Database)
                .ReadPage(new(receipt.Facts.RunId, receipt.Facts.AttemptId, -1, 50)).Items);
            Assert.Equal(RunImageOutcome.Captured, original.Outcome);
        });
        using var owner = InstanceLease.Acquire(instance, new());
        Assert.Throws<IOException>(() => InstanceLease.Acquire(instance, new()));
        var database = NexusStateDatabase.OpenExisting(instance, Path.Combine(root, "owned-image-inspection"),
            new JournalStartupAdmission(instance, new(), null, null, null), owner);
        var saved = Assert.Single(new ImageCatalogReader(instance, database)
            .ReadPage(new(original.Key.RunId, original.Key.AttemptId, -1, 50)).Items);
        Assert.Equal(original, saved);
        using (var png = new ImageCatalogReader(instance, database)
            .OpenOriginal(saved.Key, saved.ResultSha256))
            Assert.Equal(saved.ImageSha256, Convert.ToHexStringLower(SHA256.HashData(png)));
        var cold = NexusStateDatabase.OpenExisting(instance, Path.Combine(root, "reopened-image-inspection"),
            new JournalStartupAdmission(instance, new(), null, null, null), owner);
        var coldReader = new ImageCatalogReader(instance, cold);
        Assert.Equal(original, Assert.Single(coldReader.ReadPage(new(original.Key.RunId, original.Key.AttemptId, -1, 50)).Items));
        using var reopened = coldReader.OpenOriginal(original.Key, original.ResultSha256);
        Assert.Equal(original.ImageSha256, Convert.ToHexStringLower(SHA256.HashData(reopened)));
    }

    [Fact(DisplayName = "The Current Catalog Preserves A Real Fifty Two Mi B Log")]
    public async Task PreservesLongLogs()
    {
        RuntimeInstance instance; string root; RunLogKey key; string snapshot;
        long length; string digest;
        await using (var fixture = new FileLogFixture("long-stdout"))
        {
            fixture.Prepare(); await fixture.Start(); await fixture.WaitExit();
            _ = await fixture.Collect(); await fixture.Complete();
            instance = fixture.Source.Instance; root = fixture.Source.Root;
            var receipt = new AttemptReceiptStore(fixture.Source.Database).Read(fixture.Binding.AttemptId)!;
            new LogCatalogProjection(instance, fixture.Source.Database, new(), fixture.Source.Lease).OnCommitted(receipt);
            key = new(fixture.Binding.RunId, fixture.Binding.AttemptId, fixture.Binding.StepId, global::NexusPipeline.Core.Records.RunLogRole.Main);
            var reader = new ExecutionLogReader(instance, fixture.Source.Database, new());
            var description = reader.Describe(key); snapshot = description.SnapshotSha256;
            Assert.InRange(description.RecordedBytes, 52L * 1024 * 1024, 64L * 1024 * 1024);
            using var original = reader.OpenOriginal(key, snapshot);
            length = original.Length; digest = Convert.ToHexStringLower(SHA256.HashData(original));
        }
        var path = Path.Combine(instance.RuntimeRoot, "state", "nexus.db");
        using var owner = InstanceLease.Acquire(instance, new());
        var database = NexusStateDatabase.OpenExisting(instance, Path.Combine(root, "long-log-image-inspection"),
            new JournalStartupAdmission(instance, new(), null, null, null), owner);
        var migrated = new ExecutionLogReader(instance, database, new());
        Assert.Equal(snapshot, migrated.Describe(key).SnapshotSha256);
        using var stream = migrated.OpenOriginal(key, snapshot);
        Assert.Equal(length, stream.Length);
        Assert.Equal(digest, Convert.ToHexStringLower(SHA256.HashData(stream)));
    }

    [Fact(DisplayName = "Unknown Image Catalog Is Rejected Without Altering Its Database Group")]
    public void RejectsUnknownCatalog()
    {
        RuntimeInstance instance; string root;
        using (var fixture = new PlanBuilderFixture())
        { instance = fixture.Instance; root = fixture.Root; }
        var path = Path.Combine(instance.RuntimeRoot, "state", "nexus.db");
        using (var connection = NexusPipeline.TestFixtures.DatabaseFixtureConnection.Open($"Data Source={path};Pooling=False;Foreign Keys=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE records.fixture_unknown_image_catalog(value INTEGER);";
            command.ExecuteNonQuery();
        }
        var before = GroupHashes(path);
        using var owner = InstanceLease.Acquire(instance, new());
        Assert.Equal("unsupported_database_catalog", Assert.Throws<IOException>(() =>
            NexusStateDatabase.OpenExisting(instance, Path.Combine(root, "unknown-image-inspection"),
                new JournalStartupAdmission(instance, new(), null, null, null), owner)).Message);
        Assert.Equal(before, GroupHashes(path));
    }

    private static string[] GroupHashes(string path) => Directory.GetFiles(Path.GetDirectoryName(path)!).Order(StringComparer.Ordinal)
        .Select(filePath =>
        {
            using var file = File.OpenRead(filePath);
            return Path.GetFileName(filePath) + ":" + Convert.ToHexStringLower(SHA256.HashData(file));
        }).ToArray();
}
