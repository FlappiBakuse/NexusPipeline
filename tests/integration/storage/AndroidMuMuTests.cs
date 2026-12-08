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

}
