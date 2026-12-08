using System.Diagnostics;
using System.Runtime.Versioning;
using NexusPipeline.Platform.Storage;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Serialization;
using NexusPipeline.Platform.Configuration;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class ExecutionSequentialTests
{
    [Fact(DisplayName = "Jobs Follow The Frozen Queue Order And Wait For The Previous Actual Family And Output Collection")]
    public async Task PreservesQueueOrder()
    {
        using var fixture = new ExecutionSequentialFixture();
        Assert.Throws<IOException>(() => fixture.Scope(1)); Assert.Equal(0, fixture.Base.Count("journal_writer_jobs"));
        var first = fixture.Create(0); Assert.Equal(1, fixture.Base.Count("journal_writer_jobs")); first.Start(); await first.Exit(); await first.Stop();
        Assert.Throws<IOException>(() => fixture.Scope(1)); Assert.Equal(1, fixture.Base.Count("journal_writer_jobs"));
        await first.Collect(); Assert.Throws<IOException>(() => fixture.Scope(2));
        await fixture.Create(1).Complete(); Assert.Equal(2, fixture.Base.Count("journal_writer_jobs"));
        await fixture.Create(2).Complete(); Assert.Equal(3, fixture.Base.Count("journal_writer_jobs"));
        Assert.Equal(fixture.Steps.Select(step => step.StepId), fixture.State.Steps.Select(step => step.StepId));
        fixture.Terminal.FreezeDispatch(fixture.ParentId, interrupted: false); fixture.Terminal.CloseUndispatched(fixture.ParentId);
        fixture.Terminal.MarkApplied(fixture.ParentId);
        var receipt = fixture.Terminal.Commit(fixture.ParentId, LifecycleOutcome.Completed, "execution_completed", null, null);
        Assert.Equal(EngineOutcome.Failed, receipt.Facts.Engine); Assert.Equal(BusinessOutcome.Unverified, receipt.Facts.Business);
        Assert.All(fixture.State.Coverage, item => Assert.Equal(StepCompletionKind.Collected, item.Kind));
        Assert.Equal(3, fixture.Base.Count("journal_writer_job_roots")); Assert.Equal(3, fixture.Base.Count("journal_writer_job_closures"));
    }

    private static void Cancel(ExecutionSequentialFixture fixture)
    {
        var state = fixture.State;
        new ExecutionCancellationStore(fixture.Source.Instance, fixture.Source.Database, new(), fixture.Source.Lease, null).Cancel(
            ExecutionCancellationStore.Identity(Guid.NewGuid(), ExecutionSequentialFixture.Subject, fixture.ParentId, state.Journal.OperationId,
                Guid.Parse(state.Attempt.RunId), Guid.Parse(state.Attempt.AttemptId)), fixture.ParentId, PlanBuilderFixture.CreatedAt);
    }
    private static async Task Ready(string marker)
    {
        var deadline = Stopwatch.StartNew();
        while (!File.Exists(marker) && deadline.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(10);
        Assert.True(File.Exists(marker));
    }
}
