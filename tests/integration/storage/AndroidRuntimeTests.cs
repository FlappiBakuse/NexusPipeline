using System.Diagnostics;
using System.Runtime.Versioning;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Execution;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class AndroidRuntimeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdersDeviceCommands(bool hooks)
    {
        var fixture = new AndroidRuntimeFixture(configuration: true, hooks: hooks, forceClose: false);
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = await fixture.RunAsync();
            Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
            Assert.Equal(BusinessOutcome.Succeeded, receipt.Facts.Business);
            var commands = fixture.Commands();
            Assert.Equal(new[] { "connect", AndroidRuntimeFixture.Endpoint }, commands[0]);
            Assert.Contains(commands, command => command.Contains("start"));
            Assert.All(commands.Skip(1), command => Assert.Equal(new[] { "-s", AndroidRuntimeFixture.Endpoint }, command.Take(2)));
        });
    }

    [Fact]
    public async Task StopsServerChildren()
    {
        var fixture = new AndroidRuntimeFixture(serverAction: "connect", forceClose: false);
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = await fixture.RunAsync();
            Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
            var pid = int.Parse(File.ReadAllText(Path.Combine(fixture.Directory, "server-ready")));
            Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
        });
    }

    [Fact]
    public async Task FirstConnectConsumesTheReadinessBudget()
    {
        var fixture = new AndroidRuntimeFixture(forceClose: false, responseAction: "connect",
            stdout: "connected to " + AndroidRuntimeFixture.Endpoint, hang: true, waitSeconds: 3);
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = await fixture.RunAsync().WaitAsync(TimeSpan.FromSeconds(25));
            Assert.Equal(EngineOutcome.Failed, receipt.Facts.Engine);
            Assert.Contains(fixture.Commands(), command => command.SequenceEqual(new[] { "connect", AndroidRuntimeFixture.Endpoint }));
            Assert.False(File.Exists(fixture.Marker + ".main"));
        });
    }

    [Fact]
    public async Task CleansReadinessTimeout()
    {
        var fixture = new AndroidRuntimeFixture(forceClose: false, responseAction: "foreground",
            stdout: "mCurrentFocus=Window{a u0 com.other.package/.Main}", waitSeconds: 3);
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = await fixture.RunAsync();
            Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
            Assert.Equal(BusinessOutcome.Unverified, receipt.Facts.Business);
            Assert.Contains(fixture.Commands(), command => command.Contains("force-stop"));
            Assert.False(File.Exists(fixture.Marker + ".main"));
        });
    }

    [Fact]
    public async Task SkipsDisabledLaunches()
    {
        var fixture = new AndroidRuntimeFixture(forceClose: false, launch: false);
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = await fixture.RunAsync();
            Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
            Assert.Empty(fixture.Commands());
        });
    }

    [Fact]
    public async Task BoundsToolOutput()
    {
        var fixture = new AndroidRuntimeFixture(forceClose: false, overflowAction: "connect");
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = await fixture.RunAsync();
            Assert.Equal(EngineOutcome.Unknown, receipt.Facts.Engine);
            Assert.False(File.Exists(fixture.Marker + ".main"));
        });
    }

    [Fact]
    public async Task PreservesToolFailures()
    {
        var fixture = new AndroidRuntimeFixture(forceClose: false, failAction: "connect");
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = await fixture.RunAsync();
            Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
            Assert.Equal(EngineOutcome.Failed, receipt.Facts.Engine);
            Assert.Equal(BusinessOutcome.Unverified, receipt.Facts.Business);
            Assert.False(File.Exists(fixture.Marker + ".main"));
        });
    }
}
