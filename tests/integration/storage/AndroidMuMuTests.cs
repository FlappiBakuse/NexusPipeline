using System.Runtime.Versioning;
using NexusPipeline.Core.Execution;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class AndroidMuMuTests
{
    [Fact]
    public async Task BindsCurrentDiscovery()
    {
        var fixture = new AndroidRuntimeFixture(mumu: true, configuration: true);
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = await fixture.RunAsync();
            Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
            Assert.True(File.Exists(fixture.Marker + ".main"));
            var mapping = Assert.Single(fixture.State.Total.Steps).Target!.Android!.Mapping!;
            Assert.Equal(0, mapping.Index);
            Assert.Equal(16384, mapping.EndpointPort);
            Assert.Contains(fixture.Commands(), command => command.SequenceEqual(new[] { "control", "-v", "0", "shutdown" }));
        });
    }

    [Fact]
    public async Task RejectsChangedPorts()
    {
        var fixture = new AndroidRuntimeFixture(mumu: true, forceClose: true);
        await fixture.ExecuteAsync(async () =>
        {
            fixture.ChangeReportedPort(16385);
            var receipt = await fixture.RunAsync();
            Assert.Equal(LifecycleOutcome.Interrupted, receipt.Facts.Lifecycle);
            Assert.Equal(BusinessOutcome.Unverified, receipt.Facts.Business);
            Assert.All(fixture.Commands().Where(command => !command.Contains("all")),
                command => Assert.Equal(new[] { "info", "-v", "0" }, command));
            Assert.False(File.Exists(fixture.Marker + ".main"));
        });
    }

    [Fact]
    public async Task RefreshesCleanupMapping()
    {
        var fixture = new AndroidRuntimeFixture(mumu: true, launch: false, forceClose: true);
        await fixture.ExecuteAsync(async () =>
        {
            await fixture.RunAsync();
            Assert.Contains(fixture.Commands(), command => command.SequenceEqual(new[] { "info", "-v", "0" }));
            Assert.Contains(fixture.Commands(), command => command.SequenceEqual(new[] { "control", "-v", "0", "shutdown" }));
        });
    }

    [Fact]
    public async Task RejectsStaleMapping()
    {
        var fixture = new AndroidRuntimeFixture(mumu: true, forceClose: true, mainWait: true);
        await fixture.ExecuteAsync(async () =>
        {
            var running = fixture.Consumer.RunNextAsync(default);
            await fixture.MainReadyAsync(); fixture.ChangeReportedPort(16385); fixture.Cancel();
            var receipt = Assert.IsType<AttemptReceipt>(await running);
            Assert.Equal(LifecycleOutcome.Cancelled, receipt.Facts.Lifecycle);
            Assert.DoesNotContain(fixture.Commands(), command => command.Contains("shutdown"));
            fixture.VerifyOriginal();
        });
    }
}
