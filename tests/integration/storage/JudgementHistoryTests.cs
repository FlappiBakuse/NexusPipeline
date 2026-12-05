using System.Diagnostics;
using System.Runtime.Versioning;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Execution.Judgement;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class JudgementHistoryTests
{
    [Fact(DisplayName = "A Collected Step Reads Its Final Result Without Repeating Its Http Request")]
    public async Task ReadsFinalHttpDecision()
    {
        using var http = new JudgementHttpFixture();
        using var fixture = new JudgementIntegrationFixture(AutomationJudgementLanguage.JavaScript,
            JudgementHttpFixture.Script("javascript", finalOnly: true));
        await using (var step = new JudgementOwnedStep(fixture, http.Observe))
        {
            step.Prepare(); step.Start();
            Assert.Equal(37, await step.Writer!.AwaitRootAsync(TimeSpan.FromSeconds(10), default));
            await step.Collect(); await step.Complete();
        }
        var source = fixture.Source;
        var state = fixture.State;
        var result = Assert.Single(StepResultCodec.Read(state.Latest.Root, state.Total));
        var judgement = Assert.IsType<RunJudgement>(RunJudgementStore.Read(source.Instance, result.Binding));
        Assert.Equal(BusinessOutcome.Succeeded, judgement.Decision?.Outcome);
        Assert.Null(judgement.Diagnostic);
        var reader = new StepEvidenceReader(source.Instance, source.Database, new());
        Assert.Equal(BusinessOutcome.Succeeded, reader.Read(result.Binding, result.Latest.Artifact, true).Business);
        Assert.Equal(1, http.Requests);
    }

    [Fact(DisplayName = "Actual Accepted Cancellation After Observation Prevents The Reply And Cannot Publish A New Script Success")]
    public async Task RejectsCancelledReplies()
    {
        using var http = new JudgementHttpFixture();
        using var fixture = new JudgementIntegrationFixture(AutomationJudgementLanguage.JavaScript,
            JudgementHttpFixture.Script("javascript"), mode: "wait");
        var observed = 0;
        async Task<JudgementProbeReply> Observe(JudgementProbeRequest request, CancellationToken token)
        {
            var reply = await http.Observe(request, token);
            fixture.Cancel();
            Volatile.Write(ref observed, 1);
            return reply;
        }
        await using var step = new JudgementOwnedStep(fixture, Observe);
        step.Prepare(); step.Start(); await fixture.Ready();
        var timer = Stopwatch.StartNew();
        while (Volatile.Read(ref observed) == 0 && timer.Elapsed < TimeSpan.FromSeconds(15))
        { step.Collector.TryRequestStop(); await Task.Delay(20); }
        Assert.Equal(1, Volatile.Read(ref observed));
        await step.Worker!.WhenIdle.WaitAsync(TimeSpan.FromSeconds(10));
        await step.Collect();
        var source = fixture.Source;
        step.CompleteCollectedCancellation();
        var state = fixture.State;
        Assert.Equal(JournalPhase.Committed, state.Journal.Phase);
        var result = Assert.Single(StepResultCodec.Read(state.Latest.Root, state.Total));
        Assert.Equal(BusinessOutcome.Unverified, result.Latest.Business);
        Assert.Equal(1, http.Requests);
        Assert.All(state.Jobs, job =>
        {
            var closure = new JobClosureStore(source.Instance, source.Database, new())
                .ReadForExecutionEvidence(state.Journal.JournalId, job.WriterId, job.JobName, job.SessionId, null);
            Assert.NotNull(closure);
            Assert.All(closure.Family, member => Assert.Equal(WriterState.Stopped, WriterStopEvidence.ObserveProcess(member)));
        });
    }
}
