using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using NexusPipeline.Extensibility.Lifecycle;
using NexusPipeline.Platform.Extensions;
using NexusPipeline.Platform.Storage;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ScopeShutdownTests
{
    [Fact(DisplayName = "Shutdown Releases Committed Managed Resources And Repeating Shutdown Preserves The Recorded Cleanup")]
    public async Task ClosesCommittedScopes()
    {
        using var fixture = new InstallRuntimeFixture(managedMode: "return");
        await fixture.InstallAsync();
        var installed = fixture.ReadInstalled()!.Metadata;
        await fixture.Activator.StopAllAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(fixture.Activator.ReadPublishedScopes());
        Assert.Equal(installed, fixture.ReadInstalled()!.Metadata);
        var called = false;
        var failure = await Assert.ThrowsAsync<IOException>(async () => await fixture.Activator.ActivateManagedAsync(
            fixture.Package.ManifestBytes, "fixture-plugin", (_, _) => { called = true; return new NeverEntry(); }, default));
        Assert.Equal("extension_scope_inventory_stopping", failure.Message); Assert.False(called);
    }

    [Fact(DisplayName = "Shutdown Timeout Keeps The Actual Late Callback And Its Resource Borrow Until The Real Callback Ends")]
    public async Task HoldsLateCallbacks()
    {
        using var fixture = new InstallRuntimeFixture(managedMode: "late");
        var running = fixture.InstallAsync();
        var cleanedPath = Path.Combine(fixture.ActivationDirectory, "cleaned.json");
        try
        {
            _ = await OwnedCrashProcess.ReadReportAsync(Path.Combine(fixture.ActivationDirectory, "activated.json"),
                TimeSpan.FromSeconds(15));
            await Assert.ThrowsAsync<TimeoutException>(() => fixture.Activator.StopAllAsync(TimeSpan.FromMilliseconds(100)));
            Assert.False(running.IsCompleted);
            Assert.False(File.Exists(cleanedPath));

            Assert.Null(fixture.Package.Catalog.Resources.TryAcquire(Guid.NewGuid(),
                [new("extension:fixture-plugin", NexusPipeline.Core.Maintenance.ResourceClaimMode.Reference)]).Lease);
        }
        finally
        {
            File.WriteAllText(Path.Combine(fixture.ActivationDirectory, "release"), "release");
            await fixture.Activator.StopAllAsync(TimeSpan.FromSeconds(5));
            await Assert.ThrowsAnyAsync<Exception>(async () => await running);
        }
        using var cleanup = JsonDocument.Parse(File.ReadAllBytes(cleanedPath));
        Assert.Equal(fixture.ActivationNonce, cleanup.RootElement.GetProperty("Nonce").GetString());
        Assert.Empty(fixture.Activator.ReadPublishedScopes());
        using var released = fixture.Package.Catalog.Resources.TryAcquire(Guid.NewGuid(),
            [new("extension:fixture-plugin", NexusPipeline.Core.Maintenance.ResourceClaimMode.Reference)]).Lease;
        Assert.NotNull(released);
    }

    private sealed class NeverEntry : IExtension
    {
        public ValueTask ActivateAsync(IExtensionScope scope, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }
}
