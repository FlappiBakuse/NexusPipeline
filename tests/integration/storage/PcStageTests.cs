using System.Runtime.Versioning;
using System.Text.Json;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class PcStageTests
{
    [Fact(DisplayName = "Without Hooks The Actual Game Reads Installed Saved Configuration Before Main And The Original File Returns Afterward")]
    public async Task InstallsBeforeMain()
    {
        var fixture = new PcStageFixture(configuration: true, hooks: false, distinctConfiguration: true);
        await fixture.ExecuteAsync(async () =>
        {
            var original = File.ReadAllBytes(fixture.Source.Configuration);
            var identity = PhysicalObjectIdentity.Read(fixture.Source.Configuration);
            var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
            Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
            using var observed = JsonDocument.Parse(File.ReadAllBytes(fixture.GameMarker));
            using var installed = JsonDocument.Parse(observed.RootElement.GetProperty("observedConfiguration").GetString()!);
            Assert.True(installed.RootElement.GetProperty("fixture").GetBoolean());
            Assert.Equal(original, File.ReadAllBytes(fixture.Source.Configuration));
            Assert.Equal(identity, PhysicalObjectIdentity.Read(fixture.Source.Configuration));
            Assert.Single(fixture.State.Jobs);
            Assert.False(File.Exists(fixture.HookMarker + ".pre")); Assert.False(File.Exists(fixture.HookMarker + ".post"));
        });
    }

}
