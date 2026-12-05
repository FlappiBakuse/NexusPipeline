using NexusPipeline.Platform.Composition;
using NexusPipeline.Platform.Maintenance;
using System.Runtime.Versioning;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ExtensionImageTests
{
    private static byte[] Image(byte suffix = 0) => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jC1sAAAAASUVORK5CYII=")
        .Concat(new[] { suffix }).ToArray();

    [Theory(DisplayName = "Database Repair Restores Registered Plugins And Their Image Links")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RebuildsRegisteredAssets(bool corrupt)
    {
        var image = Image();
        var imageId = ExtensionDocumentRows.Digest(image);
        RuntimeInstance instance;
        PayloadApplyRoots roots;
        ExtensionReleaseTrust trust;
        using (var fixture = new InstallRuntimeFixture(managedMode: "frontend"))
        {
            var owner = fixture.Package.Catalog;
            instance = owner.Instance;
            roots = fixture.Roots;
            trust = new(new Dictionary<string, byte[]> { ["fixture-only"] = owner.Signer.ExportSubjectPublicKeyInfo() },
                ExtensionCatalogFixture.MetadataRoot, [ExtensionCatalogFixture.Artifacts], 1, 1);
            var frontend = await FrontendInstalledTests.OpenAsync(fixture);
            try
            {
                await Invoke(frontend, "image-write", Input("settings", 0, [imageId], image), Guid.NewGuid());
                Assert.Equal("fixture-plugin", Assert.Single(new ExtensionInstallRegistry(instance).Read()).ExtensionId);
            }
            finally { await fixture.Activator.StopAllAsync(TimeSpan.FromSeconds(10)); }
            Directory.Move(fixture.ActivationDirectory, fixture.ActivationDirectory + "-original");
            Directory.CreateDirectory(fixture.ActivationDirectory);
        }
        var stray = Path.Combine(roots.ExtensionPayloadRoot, "waiting-removal");
        Directory.CreateDirectory(stray);
        File.Copy(Path.Combine(roots.ExtensionPayloadRoot, "fixture-plugin", "manifest.json"), Path.Combine(stray, "manifest.json"));
        var strayData = Path.Combine(instance.RuntimeRoot, "data", "plugins", "waiting-removal");
        Directory.CreateDirectory(strayData);
        File.WriteAllText(Path.Combine(strayData, "settings.json"), "{}");
        var path = new RuntimeLayout(instance).Database;
        if (corrupt) File.WriteAllBytes(path, [0, 1, 2]);
        else File.Delete(path);

        using var lease = InstanceLease.Acquire(instance, new());
        var database = NexusStateDatabase.OpenCurrent(instance, lease);
        Assert.True(database.Recovery.RequiresConfirmation);
        var index = new StartupJournalRecovery(instance, new(), database, roots, null).Recover(lease);
        var resources = new ResourceLeaseManager(new HostLifecycle(index, TimeProvider.System));
        await using var runtime = new ExtensionRuntimeLifecycle(instance, database, lease, new(), roots, resources, index, new(), trust);
        runtime.ConfigurePorts(new(null, null, null, null, null, null, null, null, null, null));
        await runtime.StartAsync(default);
        var restored = Assert.Single(runtime.ReadStates());
        Assert.Equal("fixture-plugin", restored.ExtensionId);
        Assert.True(restored.IsInstalled);
        Assert.True(restored.DesiredEnabled);
        Assert.True(restored.ActivationId.HasValue, restored.UnavailableReason);
        Assert.True(Directory.Exists(stray));
        using var connection = DatabaseConnections.Open(path, readOnly: true, allowPooling: true);
        Assert.NotNull(ExtensionDocumentRows.Read(connection, null, "fixture-plugin", "settings", database.ExtensionAssets));
        Assert.Null(ExtensionDocumentRows.Read(connection, null, "waiting-removal", "settings", database.ExtensionAssets));
        Assert.Equal(imageId, Assert.Single(ExtensionImageRows.List(connection, null, "fixture-plugin", "settings")).Id);
        Assert.Equal(image, ExtensionImageRows.Read(connection, null, "fixture-plugin", imageId, database.ExtensionAssets).Content.ToArray());
    }

    [Fact(DisplayName = "Installed Images Share One Document Cas Deduplicate And Retire Only After The Last Saved Reference")]
    public async Task CommitsReferences()
    {
        using var fixture = new InstallRuntimeFixture(managedMode: "frontend");
        var frontend = await FrontendInstalledTests.OpenAsync(fixture);
        var first = Image(); var second = Image(1);
        var firstId = ExtensionDocumentRows.Digest(first); var secondId = ExtensionDocumentRows.Digest(second);
        var operation = Guid.NewGuid();
        try
        {
            var input = Input("settings", 0, [firstId], first);
            _ = await Invoke(frontend, "image-write", input, operation);
            var assets = Path.Combine(fixture.Package.Catalog.Database.RuntimeRoot, "data", "plugins", "fixture-plugin");
            Assert.True(File.Exists(Path.Combine(assets, "settings.json")));
            Assert.Equal(first, File.ReadAllBytes(Path.Combine(assets, "images", firstId + ".png")));
            _ = await Invoke(frontend, "image-write", Input("other", 0, [firstId], first), Guid.NewGuid());
            Assert.Single((await Invoke(frontend, "image-list", new { name = "settings" })).EnumerateArray());
            _ = await Invoke(frontend, "image-write", Input("settings", 1, [secondId], second), Guid.NewGuid());
            Assert.Equal(Convert.ToBase64String(first), (await Invoke(frontend, "image-read", new { id = firstId })).GetProperty("Content").GetString());
            var replay = await Invoke(frontend, "image-write", input, operation);
            Assert.False(replay.GetProperty("IsNew").GetBoolean()); Assert.Equal(1, replay.GetProperty("Revision").GetInt64());
            _ = await Invoke(frontend, "image-write", Input("other", 1, [], null), Guid.NewGuid());
            await Assert.ThrowsAsync<IOException>(() => Invoke(frontend, "image-read", new { id = firstId }));
            Assert.False(File.Exists(Path.Combine(assets, "images", firstId + ".png")));
            Assert.Equal(secondId, (await Invoke(frontend, "image-read", new { id = secondId })).GetProperty("Info").GetProperty("Id").GetString());
            var failed = Guid.NewGuid();
            await Assert.ThrowsAsync<SqliteException>(() => Invoke(frontend, "image-write", Input("settings", 2, [new string('a', 64)], null), failed));
            var saved = await Invoke(frontend, "image-write", Input("settings", 2, [secondId], null), failed);
            Assert.Equal(3, saved.GetProperty("Revision").GetInt64());
            await Assert.ThrowsAsync<InvalidOperationException>(() => Invoke(frontend, "image-write", Input("settings", 2, [], null), Guid.NewGuid()));
            Assert.Single((await Invoke(frontend, "image-list", new { name = "settings" })).EnumerateArray());
        }
        finally { await fixture.Activator.StopAllAsync(TimeSpan.FromSeconds(10)); }
        Assert.Equal("extension_activation_not_published",
            (await Assert.ThrowsAsync<IOException>(() => Invoke(frontend, "image-read", new { id = secondId }))).Message);
    }

    [Fact(DisplayName = "Capacity Failure Rolls Back The Image Its References And The Document Without Consuming The Operation")]
    public async Task RollsBackCapacity()
    {
        using var fixture = new InstallRuntimeFixture(managedMode: "frontend");
        var frontend = await FrontendInstalledTests.OpenAsync(fixture); var ids = new List<string>();
        try
        {
            for (byte index = 0; index < 32; index++)
            {
                var image = Image(index); ids.Add(ExtensionDocumentRows.Digest(image));
                _ = await Invoke(frontend, "image-write", Input("settings", index, ids.ToArray(), image), Guid.NewGuid());
            }
            var addition = Image(32); var id = ExtensionDocumentRows.Digest(addition); var operation = Guid.NewGuid();
            var originalIds = ids.Order(StringComparer.Ordinal).ToArray();
            Assert.Equal(originalIds, ReadImageIds(fixture));
            Assert.Equal("extension_image_inventory_limit",
                (await Assert.ThrowsAsync<IOException>(() => Invoke(frontend, "image-write", Input("overflow", 0, [id], addition), operation))).Message);
            Assert.Empty((await Invoke(frontend, "image-list", new { name = "overflow" })).EnumerateArray());
            Assert.Equal("extension_image_unavailable", (await Assert.ThrowsAsync<IOException>(() => Invoke(frontend, "image-read", new { id }))).Message);
            Assert.Equal(originalIds, ReadImageIds(fixture));
            var retried = await Invoke(frontend, "image-write", Input("overflow", 0, [], null), operation);
            Assert.True(retried.GetProperty("IsNew").GetBoolean());
            Assert.Equal(1, retried.GetProperty("Revision").GetInt64());
            var listed = await Invoke(frontend, "image-list", new { name = "settings" });
            Assert.Equal(originalIds, listed.EnumerateArray().Select(image => image.GetProperty("Id").GetString()).Order(StringComparer.Ordinal));
            Assert.Equal(originalIds, ReadImageIds(fixture));
        }
        finally { await fixture.Activator.StopAllAsync(TimeSpan.FromSeconds(10)); }
    }

    [Theory(DisplayName = "Unrecognized Retirement Bytes Or Prior Orphans Preserve The Original Image And Saved Document")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreservesUnknownImages(bool orphan)
    {
        using var fixture = new InstallRuntimeFixture(managedMode: "frontend");
        var frontend = await FrontendInstalledTests.OpenAsync(fixture); var image = Image(); var id = ExtensionDocumentRows.Digest(image);
        try
        {
            _ = await Invoke(frontend, "image-write", Input("settings", 0, [id], image), Guid.NewGuid());
            var catalog = fixture.Package.Catalog;
            using var connection = DatabaseConnections.Open(catalog.Database.DatabasePath, false, true);
            using var command = connection.CreateCommand();
            var unknown = orphan ? image : Image(7);
            var file = Path.Combine(catalog.Database.RuntimeRoot, "data", "plugins", "fixture-plugin", "images", id + ".png");
            if (orphan)
            {
                command.CommandText = "DELETE FROM main.extension_image_references WHERE extension_id='fixture-plugin';";
                command.ExecuteNonQuery();
            }
            else File.WriteAllBytes(file, unknown);
            await Assert.ThrowsAsync<IOException>(() => Invoke(frontend, "image-write", Input("settings", 1, [], null), Guid.NewGuid()));
            Assert.Equal(orphan ? 0 : 1, (await Invoke(frontend, "image-list", new { name = "settings" })).GetArrayLength());
            Assert.Equal(unknown, File.ReadAllBytes(file));
            command.CommandText = "SELECT revision FROM main.extension_documents WHERE extension_id='fixture-plugin' AND name='settings';";
            Assert.Equal(1L, command.ExecuteScalar());
        }
        finally { await fixture.Activator.StopAllAsync(TimeSpan.FromSeconds(10)); }
    }

    private static object Input(string name, long revision, string[] ids, byte[]? image) => new
    { name, revision, ids, value = new { selected = ids.FirstOrDefault() }, addition = image is null ? null : new { type = "image/png", content = Convert.ToBase64String(image) } };

    private static async Task<JsonElement> Invoke(InstalledFrontend frontend, string operation, object input, Guid? operationId = null)
    {
        var result = await frontend.InvokeAsync(operation, operationId, "images:caller", false,
            JsonSerializer.SerializeToUtf8Bytes(input), () => { }, default, "application/json", null, default, default);
        using var parsed = JsonDocument.Parse(result.Content); return parsed.RootElement.Clone();
    }

    private static string[] ReadImageIds(InstallRuntimeFixture fixture)
    {
        using var connection = DatabaseConnections.Open(fixture.Package.Catalog.Database.DatabasePath, readOnly: true, allowPooling: true);
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT image_id FROM {DatabaseTables.Name("extension_images")} WHERE extension_id='fixture-plugin' ORDER BY image_id;";
        using var rows = command.ExecuteReader();
        var result = new List<string>();
        while (rows.Read()) result.Add(rows.GetString(0));
        return result.ToArray();
    }
}
