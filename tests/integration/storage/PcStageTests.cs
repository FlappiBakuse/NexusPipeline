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
    [Fact(DisplayName = "A Real Gui Launcher Can Exit While Only Its Verified Living Game Receives The Retained Lifetime")]
    public async Task RetainsVerifiedGame()
    {
        var fixture = new PcStageFixture(forceClose: false, hooks: false, targetMode: "launcher");
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
            Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
            await fixture.AwaitGameAsync();
            Assert.True(fixture.GameIsAlive);
        });
    }

    [Fact(DisplayName = "A Game That Actually Exits During Main Has A Real Stopped Receipt Even When The Policy Would Retain A Living Game")]
    public async Task RecordsExitedGame()
    {
        var fixture = new PcStageFixture(forceClose: false, mainWait: true, hooks: false, gameCanExit: true);
        await fixture.ExecuteAsync(async () =>
        {
            var running = fixture.Consumer.RunNextAsync(default);
            await fixture.AwaitMainAsync(); await fixture.ExitGameAsync(); fixture.Cancel();
            var receipt = Assert.IsType<AttemptReceipt>(await running);
            Assert.Equal(LifecycleOutcome.Cancelled, receipt.Facts.Lifecycle);
            Assert.False(fixture.GameIsAlive);
            Assert.Equal(0, fixture.Consumer.Queue.PendingReconciliationCount);
        });
    }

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

    [Theory(DisplayName = "Pre Then Owned Game Then Main Uses Independent Jobs And Restores Configuration After Post")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SeparatesTargetJobs(bool configuration)
    {
        var fixture = new PcStageFixture(configuration);
        await fixture.ExecuteAsync(async () =>
        {
            var original = File.ReadAllBytes(fixture.Source.Configuration);
            var identity = PhysicalObjectIdentity.Read(fixture.Source.Configuration);
            var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
            var state = fixture.State;
            Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
            Assert.Equal(EngineOutcome.Succeeded, receipt.Facts.Engine); Assert.Equal(BusinessOutcome.Succeeded, receipt.Facts.Business);
            Assert.True(File.Exists(fixture.GameMarker));
            var main = Assert.Single(StepResultCodec.Read(state.Latest.Root, state.Total));
            Assert.Equal(EngineOutcome.Succeeded, main.Latest.Engine); Assert.Equal(BusinessOutcome.Succeeded, main.Latest.Business);
            Assert.True(File.Exists(fixture.HookMarker + ".pre")); Assert.True(File.Exists(fixture.HookMarker + ".post"));
            Assert.Equal(original, File.ReadAllBytes(fixture.Source.Configuration)); Assert.Equal(identity, PhysicalObjectIdentity.Read(fixture.Source.Configuration));
            Assert.Equal(0, fixture.Consumer.Queue.PendingReconciliationCount);
            var bound = JournalCapacityPolicy.Measure(state.Total);
            var history = new OperationStateStore(fixture.Source.Instance, new()).ReadAllRevisions(fixture.Accepted.JournalId);
            Assert.True(history.Count <= bound.Revisions); Assert.True(history.Sum(item => item.Export().LongLength) <= bound.HistoryBytes);
        });
    }

    [Theory(DisplayName = "A Real Target Stage Failure Never Becomes A Main Failure Or Starts Post")]
    [InlineData("invalid", TargetExecutionOutcome.LaunchFailed)]
    [InlineData("timeout", TargetExecutionOutcome.ReadinessTimedOut)]
    public async Task PreservesStageFailure(string mode, TargetExecutionOutcome expected)
    {
        var fixture = new PcStageFixture(targetMode: mode);
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
            var state = fixture.State;
            Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
            Assert.Equal(EngineOutcome.Failed, receipt.Facts.Engine); Assert.Equal(BusinessOutcome.Unverified, receipt.Facts.Business);
            var primary = Assert.Single(StepResultCodec.Read(state.Latest.Root, state.Total));
            Assert.Equal(EngineOutcome.NotStarted, primary.Latest.Engine); Assert.Equal(BusinessOutcome.Unverified, primary.Latest.Business);
            Assert.Null(new StepEvidenceReader(fixture.Source.Instance, fixture.Source.Database, new()).Context(primary.Binding, "process").Root);
            var reason = expected == TargetExecutionOutcome.LaunchFailed ? "execution_target_launch_failed" : "execution_target_readiness_timeout";
            Assert.Equal(reason, TargetResult.Read(state.Latest.Root, primary.Binding.StepId)?.Reason);
            Assert.False(File.Exists(fixture.HookMarker + ".main")); Assert.False(File.Exists(fixture.HookMarker + ".post"));
            Assert.Equal(0, fixture.Consumer.Queue.PendingReconciliationCount);
        });
    }

    [Fact(DisplayName = "A Preexisting Ready Game Is Observed Without Receiving A Kill Authority Even With Force Close")]
    public async Task PreservesPreexistingOwnership()
    {
        var fixture = new PcStageFixture(external: true);
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
            Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
            Assert.True(fixture.GameIsAlive);
        });
    }

    [Theory(DisplayName = "Launch Disabled Runs Main Without Allocating Or Starting A Target Job")]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task SkipsDisabledLaunch(bool configuration, bool hooks)
    {
        var fixture = new PcStageFixture(configuration: configuration, launch: false, hooks: hooks);
        await fixture.ExecuteAsync(async () =>
        {
            var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
            Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
            Assert.False(File.Exists(fixture.GameMarker)); Assert.True(File.Exists(fixture.HookMarker + ".main"));
        });
    }

    [Theory(DisplayName = "Actual Cancellation Closes All Necessary Writers Before The Frozen Game Cleanup Decision")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosesNecessaryWriters(bool forceClose)
    {
        var fixture = new PcStageFixture(forceClose: forceClose, mainWait: true);
        await fixture.ExecuteAsync(async () =>
        {
            var running = fixture.Consumer.RunNextAsync(default);
            await fixture.AwaitMainAsync(); fixture.Cancel();
            var receipt = Assert.IsType<AttemptReceipt>(await running);
            Assert.Equal(LifecycleOutcome.Cancelled, receipt.Facts.Lifecycle);
            var state = fixture.State;
            Assert.All(state.Jobs, writer =>
            {
                Assert.NotNull(writer.ClosedElapsedMilliseconds);
                var closure = new JobClosureStore(fixture.Source.Instance, fixture.Source.Database, new())
                    .ReadForExecutionEvidence(state.Journal.JournalId, writer.WriterId, writer.JobName, writer.SessionId, null);
                Assert.NotNull(closure);
                Assert.All(closure.Family, member => Assert.Equal(WriterState.Stopped, WriterStopEvidence.ObserveProcess(member)));
            });
            Assert.Equal(!forceClose, fixture.GameIsAlive);
            Assert.False(File.Exists(fixture.HookMarker + ".post")); Assert.Equal(0, fixture.Consumer.Queue.PendingReconciliationCount);
        });
    }
}
