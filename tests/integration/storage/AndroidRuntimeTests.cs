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

}
