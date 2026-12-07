using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Control;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class FrontendInstalledTests
{
    [Fact(DisplayName = "Installed Frontend Reads Wait For In Progress Recovery Publication")]
    public async Task WaitsForPublication()
    {
        using var fixture = new InstallRuntimeFixture(managedMode: "frontend");
        var frontend = await OpenAsync(fixture);
        var catalog = fixture.Package.Catalog;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var publisher = Task.Run(() => catalog.Lease.PublishExecution(() =>
        {
            var blocked = catalog.Index.BlockUnknown("recovery_verification_in_progress");
            entered.Set();
            try { Assert.True(release.Wait(TimeSpan.FromSeconds(10))); }
            finally { catalog.Index.PublishVerified(blocked.Revision, blocked.Revision + 1, blocked.Isolations); }
        }));
        Task<JsonElement>? read = null;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            var waiting = catalog.Lease.WaitForNextExecutionPublication();
            read = Task.Run(async () => await frontend.ReadManifestAsync(default));
            Assert.Same(waiting, await Task.WhenAny(waiting, read).WaitAsync(TimeSpan.FromSeconds(5)));
            await waiting;
            Assert.False(read.IsCompleted);
        }
        finally { release.Set(); await publisher; }
        try { Assert.Equal("fixture-plugin", (await read!).GetProperty("extensionId").GetString()); }
        finally { await fixture.Activator.StopAllAsync(TimeSpan.FromSeconds(10)); }
    }


    [Fact(DisplayName = "An Installed Browser Module Reads Only Declared Original Assets And Uses The Actual Sdk Handler")]
    public async Task ReadsInstalledAssets()
    {
        using var fixture = new InstallRuntimeFixture(managedMode: "frontend");
        var frontend = await OpenAsync(fixture);
        try
        {
            Assert.Equal("fixture-plugin", (await frontend.ReadManifestAsync(default)).GetProperty("extensionId").GetString());
            Assert.Equal("export const identity = 'fixture';\n", System.Text.Encoding.UTF8.GetString(await frontend.ReadAssetAsync("entry", default)));
            Assert.Contains(".fixture", System.Text.Encoding.UTF8.GetString(await frontend.ReadAssetAsync("0", default)));
            var assets = await frontend.ReadAssetsAsync(default);
            Assert.Equal(await frontend.ReadAssetAsync("entry", default), assets.Entry);
            Assert.Equal(await frontend.ReadAssetAsync("0", default), Assert.Single(assets.Styles));
            var entry = Path.Combine(fixture.Target, "frontend", "main.js");
            Assert.Throws<IOException>(() => File.WriteAllText(entry, "replaced"));
            var sibling = Path.Combine(fixture.Target, "unexpected.js");
            File.WriteAllText(sibling, "unexpected");
            try
            {
                await Assert.ThrowsAsync<IOException>(() => frontend.ReadAssetAsync("entry", default).AsTask());
                await Assert.ThrowsAsync<IOException>(() => frontend.ReadAssetsAsync(default).AsTask());
            }
            finally { File.Delete(sibling); }
            Assert.Equal("export const identity = 'fixture';\n", System.Text.Encoding.UTF8.GetString(await frontend.ReadAssetAsync("entry", default)));
            await Assert.ThrowsAsync<IOException>(() => frontend.ReadAssetAsync("../entry.dll", default).AsTask());
            await Assert.ThrowsAsync<IOException>(() => frontend.ReadAssetAsync("1", default).AsTask());
            var clientId = Guid.NewGuid();
            var result = await frontend.InvokeAsync("read-state", null, "remote:actual", false,
                JsonSerializer.SerializeToUtf8Bytes(new { clientId = Guid.NewGuid() }), () => { }, default, clientId: clientId, contentType: "application/json", fileName: null, clientLifetime: default);
            using var json = JsonDocument.Parse(result.Content);
            Assert.Equal("remote:actual", json.RootElement.GetProperty("SubjectId").GetString());
            Assert.False(json.RootElement.GetProperty("IsLocal").GetBoolean());
            Assert.Equal(clientId, json.RootElement.GetProperty("ClientId").GetGuid());
            var anonymous = await frontend.InvokeAsync("read-state", null, "remote:actual", false,
                JsonSerializer.SerializeToUtf8Bytes(new { clientId }), () => { }, default, "application/json", null, default, default);
            using var withoutClient = JsonDocument.Parse(anonymous.Content);
            Assert.Equal(JsonValueKind.Null, withoutClient.RootElement.GetProperty("ClientId").ValueKind);
        }
        finally { await fixture.Activator.StopAllAsync(TimeSpan.FromSeconds(10)); }
        await Assert.ThrowsAnyAsync<Exception>(() => frontend.ReadAssetAsync("entry", default).AsTask());
        await Assert.ThrowsAnyAsync<Exception>(() => frontend.ReadAssetsAsync(default).AsTask());
        using var released = File.Open(Path.Combine(fixture.Target, "frontend", "main.js"), FileMode.Open, FileAccess.Write, FileShare.Read);
    }

    [Theory(DisplayName = "Installed Browser Operations Preserve The Host Permission Categories And Require Write Identity")]
    [InlineData("save-state", ControlCapability.SettingsWrite)]
    [InlineData("reveal", ControlCapability.SecretRead)]
    [InlineData("login", ControlCapability.Desktop)]
    public async Task RequiresWriteIdentity(string operation, ControlCapability capability)
    {
        using var fixture = new InstallRuntimeFixture(managedMode: "frontend");
        var frontend = await OpenAsync(fixture);
        try
        {
            Assert.Equal(capability, await frontend.CapabilityAsync(operation, default));
            await Assert.ThrowsAsync<IOException>(() => frontend.InvokeAsync(operation, null, "local", true,
                "{}"u8.ToArray(), () => { }, default, "application/json", null, default, default).AsTask());
            var id = Guid.NewGuid();
            var result = await frontend.InvokeAsync(operation, id, "local", true, "{}"u8.ToArray(), () => { }, default, "application/json", null, default, default);
            using var json = JsonDocument.Parse(result.Content);
            Assert.Equal(id, json.RootElement.GetProperty("OperationId").GetGuid());
        }
        finally { await fixture.Activator.StopAllAsync(TimeSpan.FromSeconds(10)); }
    }

    [Fact(DisplayName = "A Completed Plugin Callback Cannot Return After Caller Authorization Has Been Revoked")]
    public async Task RechecksCaller()
    {
        using var fixture = new InstallRuntimeFixture(managedMode: "frontend");
        var frontend = await OpenAsync(fixture);
        try
        {
            var allowed = true;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var held = StartHeldRead(fixture, frontend, () =>
            {
                if (!Volatile.Read(ref allowed)) throw new UnauthorizedAccessException("fixture_caller_revoked");
            }, deadline.Token);
            try
            {
                await RequireHeldReadAsync(held);
                Volatile.Write(ref allowed, false);
            }
            finally { File.WriteAllText(held.Marker + "-release", "release"); }
            var revoked = await Assert.ThrowsAsync<UnauthorizedAccessException>(() => held.Result);
            Assert.Equal("fixture_caller_revoked", revoked.Message);
            await Assert.ThrowsAnyAsync<JsonException>(() => frontend.InvokeAsync("bad-json", null, "local", true,
                "{}"u8.ToArray(), () => { }, default, "application/json", null, default, default).AsTask());
            var missing = await Assert.ThrowsAsync<IOException>(() => frontend.CapabilityAsync("missing", default).AsTask());
            Assert.Equal("extension_frontend_operation_unavailable", missing.Message);
        }
        finally { await fixture.Activator.StopAllAsync(TimeSpan.FromSeconds(10)); }
    }

    [Fact(DisplayName = "Stopping An Installed Scope Cancels And Drains Its Actual Frontend Callback Before Releasing Files")]
    public async Task DrainsStoppedCalls()
    {
        using var fixture = new InstallRuntimeFixture(managedMode: "frontend");
        var frontend = await OpenAsync(fixture);
        var work = frontend.InvokeAsync("wait", null, "local", true, "{}"u8.ToArray(), () => { }, default, "application/json", null, default, default).AsTask();
        try
        {
            using var entered = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!File.Exists(Path.Combine(fixture.ActivationDirectory, "frontend-entered")))
                await Task.Delay(20, entered.Token);
            Assert.True(File.Exists(Path.Combine(fixture.ActivationDirectory, "frontend-entered")));
            await fixture.Activator.StopAllAsync(TimeSpan.FromSeconds(10));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
            Assert.True(File.Exists(Path.Combine(fixture.ActivationDirectory, "frontend-stopped")));
            Assert.True(File.Exists(Path.Combine(fixture.ActivationDirectory, "cleaned.json")));
        }
        finally { await fixture.Activator.StopAllAsync(TimeSpan.FromSeconds(10)); }
    }

    [Fact(DisplayName = "Retiring A Verified Client Cancels Its Actual Installed Callback Without Stopping The Shared Extension")]
    public async Task RetiresClientCalls()
    {
        using var fixture = new InstallRuntimeFixture(managedMode: "frontend");
        var frontend = await OpenAsync(fixture);
        using var client = new CancellationTokenSource();
        var work = frontend.InvokeAsync("wait", null, "local", true, "{}"u8.ToArray(), () => { }, default,
            clientId: Guid.NewGuid(), clientLifetime: client.Token, contentType: "application/json", fileName: null).AsTask();
        try
        {
            using var entered = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (!File.Exists(Path.Combine(fixture.ActivationDirectory, "frontend-entered"))) await Task.Delay(20, entered.Token);
            client.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work);
            Assert.True(File.Exists(Path.Combine(fixture.ActivationDirectory, "frontend-stopped")));
            Assert.False(File.Exists(Path.Combine(fixture.ActivationDirectory, "cleaned.json")));
            _ = await frontend.InvokeAsync("read-state", null, "another:client", false, "{}"u8.ToArray(), () => { }, default, "application/json", null, default, default);
        }
        finally { await fixture.Activator.StopAllAsync(TimeSpan.FromSeconds(10)); }
    }

    [Fact(DisplayName = "Installed Image Reads Use Only Read Operations Original Asset Identity And Current Caller")]
    public async Task ReadsScopedImages()
    {
        using var fixture = new InstallRuntimeFixture(managedMode: "frontend");
        var frontend = await OpenAsync(fixture);
        try
        {
            var result = await frontend.ReadImageAsync("cover", "one", "remote:images", false, () => { }, default);
            Assert.Equal("image/png", result.ContentType); Assert.Equal(0x89, result.Content.Span[0]);
            await Assert.ThrowsAsync<IOException>(() => frontend.ReadImageAsync("save-state", "one", "local", true, () => { }, default).AsTask());
            await Assert.ThrowsAsync<IOException>(() => frontend.ReadImageAsync("cover", "../one", "local", true, () => { }, default).AsTask());
            await Assert.ThrowsAsync<IOException>(() => frontend.ReadImageAsync("read-state", "one", "local", true, () => { }, default).AsTask());
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() => frontend.ReadImageAsync("cover", "one", "remote:images", false,
                () => throw new UnauthorizedAccessException(), default).AsTask());
        }
        finally { await fixture.Activator.StopAllAsync(TimeSpan.FromSeconds(10)); }
        await Assert.ThrowsAnyAsync<Exception>(() => frontend.ReadImageAsync("cover", "one", "local", true, () => { }, default).AsTask());
    }


    private static (Guid Id, string Marker, Task<FrontendContent> Result) StartHeldRead(InstallRuntimeFixture fixture,
        InstalledFrontend frontend, Action requireCaller, CancellationToken cancellation)
    {
        var id = Guid.NewGuid();
        return (id, Path.Combine(fixture.ActivationDirectory, "frontend-read-" + id.ToString("N")),
            frontend.InvokeAsync("coordinated-read", null, "local", true, JsonSerializer.SerializeToUtf8Bytes(new { id }),
                requireCaller, cancellation, "application/json", null, default, default).AsTask());
    }

    private static async Task RequireHeldReadAsync((Guid Id, string Marker, Task<FrontendContent> Result) held)
    {
        var entered = await OwnedCrashProcess.ReadReportAsync(held.Marker + ".json", TimeSpan.FromSeconds(10));
        Assert.Equal(held.Id, entered.GetProperty("id").GetGuid());
        Assert.False(held.Result.IsCompleted);
    }

    internal static async Task<InstalledFrontend> OpenAsync(InstallRuntimeFixture fixture)
    {
        var result = await fixture.InstallAsync();
        Assert.True(result.IsEnabled);

        var catalog = fixture.Package.Catalog;
        return Assert.IsType<InstalledFrontend>(fixture.Activator.RequirePublishedRuntime("fixture-plugin").Frontend);
    }
}
