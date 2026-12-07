using System.Runtime.Versioning;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Extensions;
using NexusPipeline.Core.Maintenance;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Networking;
using NexusPipeline.Core.Settings;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.Platform.Maintenance;
using Xunit;
using NexusPipeline.Platform.Settings;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
[Collection("SerialNative")]
public sealed class OwnedDownloadTests
{
    [Theory(DisplayName = "Real Update And Package Services Keep Shared Download Ownership Across Success Cancellation Invalid Bytes Replacement And Cleanup Failure")]
    [InlineData(false, "success")] [InlineData(true, "success")]
    [InlineData(false, "cancel")] [InlineData(true, "cancel")]
    [InlineData(false, "size")] [InlineData(true, "size")]
    [InlineData(false, "digest")] [InlineData(true, "digest")]
    [InlineData(false, "replace")] [InlineData(true, "replace")]
    [InlineData(false, "cleanup")] [InlineData(true, "cleanup")]
    public async Task ProtectsServiceDownloads(bool update, string fault)
    {
        if (update) await UpdateDownload(fault);
        else await PackageDownload(fault);
    }

    private static async Task PackageDownload(string fault)
    {
        using var stop = new CancellationTokenSource(); DownloadBodyFixture? body = null;
        await using var fixture = new PackageServiceFixture(artifactContent: () => body!.Content());
        var owner = fixture.Package.Catalog;
        body = new(File.ReadAllBytes(fixture.Package.Archive), owner.Instance.RuntimeRoot, fault, stop);
        var catalog = await fixture.Service.RefreshAsync("local", ExtensionStoreChannel.Stable, default);
        var error = await Record.ExceptionAsync(async () =>
        {
            var details = await fixture.Service.CatalogDetailsAsync(catalog.Identity, "fixture-plugin", stop.Token);
            Assert.NotNull(details); Assert.Equal("fixture-plugin", details.Manifest.GetProperty("extensionId").GetString());
        });
        RequireTransferResult(body, fault, error, update: false);
        body.RequireReleased(owner.Resources); Assert.Empty(fixture.Runtime.ReadStates());
    }

    private static async Task UpdateDownload(string fault)
    {
        var root = Path.Combine(Environment.GetEnvironmentVariable("NEXUS_TEST_ROOT")!, "update-download-" + Guid.NewGuid().ToString("N"));
        var target = Path.Combine(root, "installed");
        var candidate = Path.Combine(root, "candidate");
        var instance = new InstanceRoot(new()).OpenOrCreate(Path.Combine(target, "runtime"));
        using var lease = InstanceLease.Acquire(instance, new());
        var database = lease.OpenState();
        ApplicationPayloadSeed.Prepare(target);
        ApplicationPayloadSeed.Write(target);
        ApplicationPayloadSeed.Prepare(candidate);
        var manifest = ApplicationPayloadSeed.Write(candidate);
        var archive = Path.Combine(root, "candidate.zip");
        ApplicationPayloadSeed.Archive(candidate, archive, manifest);
        var feed = UpdateSourceSeed.Register(instance, database, archive, manifest, UpdateSourceSeed.StoreBinding(), "0.18.0");
        var index = new RecoveryIndex(); index.PublishVerified(0, 1, []);
        var resources = new ResourceLeaseManager(new HostLifecycle(index, TimeProvider.System));
        using var stop = new CancellationTokenSource();
        var body = new DownloadBodyFixture(feed.Archive, instance.RuntimeRoot, fault, stop);
        var roots = new PayloadApplyRoots(target, Path.Combine(instance.RuntimeRoot, "extensions"));
        await using var service = new HostUpdateService(instance, database, lease, resources, new(), roots,
            UpdateReleaseTrust.Configured(), () => new HttpClient(new DownloadHandler(body)), null);
        var request = new HostUpdateRequest(Guid.NewGuid(), "download-fixture", feed.Identity,
            "0.18.0", HostUpdateTiming.Now, new(UpdateWindowMode.Headless, false, "/"));
        var error = await Record.ExceptionAsync(() => service.PrepareAsync(request, stop.Token, null));
        RequireTransferResult(body, fault, error, update: true);
        body.RequireReleased(resources);
        Assert.Empty(new OperationRecoveryStore(database).ReadSnapshot().Journals);
    }

    private static void RequireTransferResult(DownloadBodyFixture body, string fault, Exception? error, bool update)
    {
        if (fault == "cleanup") Assert.StartsWith(update ? "maintenance_download_cleanup_pending" : "extension_download_cleanup_pending",
            Assert.IsType<AggregateException>(error).Message);
        else if (fault == "cancel") Assert.IsAssignableFrom<OperationCanceledException>(error);
        else if (fault is "size" or "digest") Assert.Equal("extension_store_download_invalid", Assert.IsType<IOException>(error).Message);
        else
        {
            Assert.True(body.ReadComplete);
            if (update) _ = Assert.IsType<IOException>(error);
            else Assert.Null(error);
            if (fault == "replace") Assert.True(body.ReplacementBlocked);
        }
    }

    private sealed class DownloadHandler(DownloadBodyFixture body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = body.Content() });
        }
    }

    [Theory(DisplayName = "An Owned Verified Download Publishes One Same Volume Object Or Reuses The Existing Exact Content")]
    [InlineData(false)] [InlineData(true)]
    public async Task AdoptsSealedArchive(bool existing)
    {
        using var fixture = new BoundPackageFixture(); fixture.Publish();
        var bytes = File.ReadAllBytes(fixture.Archive);
        var entry = fixture.Catalog.Store.ReadCached(ExtensionStoreChannel.Stable)!.Entries.Single();
        var blobs = fixture.Blobs;
        var reference = new BlobReference($"blobs/content/{entry.ArtifactSha256}.bin", entry.ArtifactBytes, entry.ArtifactSha256);
        if (existing) blobs.PersistContent(fixture.Archive,
            new(Path.GetFileName(fixture.Archive), FileObjectKind.File, entry.ArtifactBytes, entry.ArtifactSha256), default);
        using var download = await OwnedExtensionDownload.Receive(fixture.Catalog.Instance, fixture.Catalog.Lease,
            fixture.Catalog.Resources, fixture.OperationId, entry, (stream, token) => stream.WriteAsync(bytes, token).AsTask(), default);
        var staging = download.ArchivePath; var original = PhysicalObjectIdentity.Read(staging);
        var path = download.Adopt(blobs, default);
        if (!existing) Assert.Equal(original, PhysicalObjectIdentity.Read(path));
        using (var package = ExtensionReceiptFiles.OpenPackage(fixture.Catalog.Instance, reference))
        {
            Assert.NotNull(package);
            Assert.Throws<IOException>(() => File.WriteAllBytes(path, [1]));
        }
        download.Dispose();
        Assert.False(File.Exists(staging)); Assert.False(Directory.Exists(Path.GetDirectoryName(staging)));
        blobs.Verify(reference);
        Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Fact(DisplayName = "Archive Adoption Rejects An Unknown Existing Target Without Overwriting Its Bytes")]
    public async Task PreservesUnknownTarget()
    {
        using var fixture = new BoundPackageFixture(); fixture.Publish();
        var bytes = File.ReadAllBytes(fixture.Archive);
        var entry = fixture.Catalog.Store.ReadCached(ExtensionStoreChannel.Stable)!.Entries.Single();
        using var download = await OwnedExtensionDownload.Receive(fixture.Catalog.Instance, fixture.Catalog.Lease,
            fixture.Catalog.Resources, fixture.OperationId, entry, (stream, token) => stream.WriteAsync(bytes, token).AsTask(), default);
        var target = ExtensionReceiptFiles.PackagePath(fixture.Catalog.Instance, BlobReference.Content(entry.ArtifactSha256, entry.ArtifactBytes));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.WriteAllBytes(target, [17, 21, 9]);
        Assert.Throws<IOException>(() => download.Adopt(fixture.Blobs, default));
        Assert.Equal(new byte[] { 17, 21, 9 }, File.ReadAllBytes(target));
    }

    [Theory(DisplayName = "An Actual Owned Download Pins The Original Archive Until Package Verification And Deletes Only Its Own Objects")]
    [InlineData(false)] [InlineData(true)]
    public async Task PinsOwnedArchive(bool chunked)
    {
        using var fixture = new BoundPackageFixture(); fixture.Publish();
        var bytes = File.ReadAllBytes(fixture.Archive);
        var entry = fixture.Catalog.Store.ReadCached(ExtensionStoreChannel.Stable)!.Entries.Single();
        await using var server = new StoreTransferFixture(chunked ? "" : $"Content-Length: {bytes.Length}\r\n", bytes, chunked);
        using var client = ProbeHttpClient.CreateStore(new(ProxyMode.None, null, ""), null);
        using var response = await client.GetAsync(server.Address, HttpCompletionOption.ResponseHeadersRead);
        var download = await OwnedExtensionDownload.Receive(fixture.Catalog.Instance, fixture.Catalog.Lease,
            fixture.Catalog.Resources, fixture.OperationId, entry,
            (stream, token) => StoreResponseReader.Artifact(response, stream, entry.ArtifactBytes, entry.ArtifactSha256, token, 268435456L, null), default);
        var path = download.ArchivePath;
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Throws<IOException>(() => File.WriteAllBytes(path, "replacement"u8.ToArray()));
        using (var input = download.OpenRead())
        using (var package = ExtensionPackageArchive.Open(input, default))
        {
            Assert.Equal(fixture.ManifestBytes, package.ReadManifest(default));
            Assert.NotEmpty(package.Files);
        }
        download.Dispose(); download.Dispose();
        Assert.False(File.Exists(path)); Assert.False(Directory.Exists(Path.GetDirectoryName(path)));
        Assert.True(Directory.Exists(new RuntimeLayout(fixture.Catalog.Instance).Downloads));
    }

    [Theory(DisplayName = "A Failed Transfer Cleans Only Its Actually Created Partial Archive And Exclusive Directory")]
    [InlineData("cancel")] [InlineData("transport")] [InlineData("digest")]
    public async Task RemovesOwnedPartials(string failure)
    {
        using var fixture = new BoundPackageFixture(); fixture.Publish();
        var original = File.ReadAllBytes(fixture.Archive);
        var entry = fixture.Catalog.Store.ReadCached(ExtensionStoreChannel.Stable)!.Entries.Single();
        using var cancellation = new CancellationTokenSource();
        var failed = OwnedExtensionDownload.Receive(fixture.Catalog.Instance, fixture.Catalog.Lease,
            fixture.Catalog.Resources, fixture.OperationId, entry, async (stream, token) =>
            {
                await stream.WriteAsync("actual partial owned bytes"u8.ToArray(), token);
                if (failure == "cancel") { await cancellation.CancelAsync(); token.ThrowIfCancellationRequested(); }
                if (failure == "transport") throw new IOException("controlled_transfer_truncated");
            }, cancellation.Token);
        if (failure == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => failed);
        else await Assert.ThrowsAnyAsync<IOException>(() => failed);
        Assert.False(Directory.Exists(OperationDirectory(fixture)));
        Assert.Equal(original, File.ReadAllBytes(fixture.Archive));
    }

    [Fact(DisplayName = "An Existing Operation Directory Is Preserved And Never Adopted As This Downloads Owned Staging")]
    public async Task RejectsExistingStaging()
    {
        using var fixture = new BoundPackageFixture(); fixture.Publish();
        var entry = fixture.Catalog.Store.ReadCached(ExtensionStoreChannel.Stable)!.Entries.Single();
        var directory = OperationDirectory(fixture); Directory.CreateDirectory(directory);
        var marker = Path.Combine(directory, "unknown.bin"); var bytes = Guid.NewGuid().ToByteArray(); File.WriteAllBytes(marker, bytes);
        var called = false;
        await Assert.ThrowsAnyAsync<IOException>(() => OwnedExtensionDownload.Receive(fixture.Catalog.Instance,
            fixture.Catalog.Lease, fixture.Catalog.Resources, fixture.OperationId, entry,
            (_, _) => { called = true; return Task.CompletedTask; }, default));
        Assert.False(called); Assert.Equal(bytes, File.ReadAllBytes(marker));
        Assert.False(File.Exists(Path.Combine(directory, "payload.zip")));
    }

    [Fact(DisplayName = "An Actual Independent Reference Prevents Creating Another Owned Download Namespace")]
    public async Task RequiresExclusiveReference()
    {
        using var fixture = new BoundPackageFixture(); fixture.Publish();
        var entry = fixture.Catalog.Store.ReadCached(ExtensionStoreChannel.Stable)!.Entries.Single();
        Directory.CreateDirectory(new RuntimeLayout(fixture.Catalog.Instance).Downloads);
        using var reference = fixture.Catalog.Resources.TryAcquire(Guid.NewGuid(),
            PhysicalResourceAdmission.Read(OperationDirectory(fixture), ResourceClaimMode.Reference, true)).Lease!;
        Assert.NotNull(reference); var called = false;
        await Assert.ThrowsAnyAsync<IOException>(() => OwnedExtensionDownload.Receive(fixture.Catalog.Instance,
            fixture.Catalog.Lease, fixture.Catalog.Resources, fixture.OperationId, entry,
            (_, _) => { called = true; return Task.CompletedTask; }, default));
        Assert.False(called); Assert.False(Directory.Exists(OperationDirectory(fixture)));
    }

    [Fact(DisplayName = "Download Cleanup Preserves An Unknown Additional Child Instead Of Recursively Removing The Directory")]
    public async Task PreservesUnknownChildren()
    {
        using var fixture = new BoundPackageFixture(); fixture.Publish();
        var bytes = File.ReadAllBytes(fixture.Archive);
        var entry = fixture.Catalog.Store.ReadCached(ExtensionStoreChannel.Stable)!.Entries.Single();
        var download = await OwnedExtensionDownload.Receive(fixture.Catalog.Instance, fixture.Catalog.Lease,
            fixture.Catalog.Resources, fixture.OperationId, entry,
            (stream, token) => stream.WriteAsync(bytes, token).AsTask(), default);
        var marker = Path.Combine(OperationDirectory(fixture), "unknown.bin");
        var unknown = Guid.NewGuid().ToByteArray(); File.WriteAllBytes(marker, unknown);
        Assert.Throws<IOException>(download.Dispose);
        Assert.Equal(unknown, File.ReadAllBytes(marker)); Assert.False(File.Exists(download.ArchivePath));
        Assert.True(Directory.Exists(OperationDirectory(fixture)));
    }

    private static string OperationDirectory(BoundPackageFixture fixture) => Path.Combine(
        new RuntimeLayout(fixture.Catalog.Instance).Downloads, "extension-" + fixture.OperationId.ToString("N"));
}
