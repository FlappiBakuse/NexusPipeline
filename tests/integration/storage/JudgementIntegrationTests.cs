using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using NexusPipeline.Core.Automation;
using NexusPipeline.Core.Configuration;
using NexusPipeline.Core.Execution;
using NexusPipeline.Platform.Execution.Judgement;
using NexusPipeline.Platform.Processes;
using NexusPipeline.Platform.Storage;
using NexusPipeline.Platform.Execution;
using NexusPipeline.Platform.Storage.Recovery;
using NexusPipeline.Platform.Storage.Sqlite;
using NexusPipeline.TestFixtures;
using Xunit;

namespace NexusPipeline.StorageTests;

[SupportedOSPlatform("windows")]
public sealed class JudgementIntegrationTests
{
    [Theory(DisplayName = "A Real Primary Collects One Final Decision Without Changing Its Exit")]
    [InlineData(AutomationJudgementLanguage.JavaScript)]
    [InlineData(AutomationJudgementLanguage.Python)]
    public async Task CollectsFinalDecision(AutomationJudgementLanguage language)
    {
        using var fixture = new JudgementIntegrationFixture(language, FinalScript(language));
        var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
        Assert.Equal(EngineOutcome.Failed, receipt.Facts.Engine); Assert.Equal(BusinessOutcome.Succeeded, receipt.Facts.Business);
        Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle); Assert.Equal(RecoveryOutcome.Restored, receipt.Facts.Recovery);
        var state = fixture.State; Assert.Single(state.Steps);
        var source = fixture.Source; var blobs = new RuntimePayloadStore(source.Instance, new());
        var result = Assert.Single(StepResultCodec.Read(state.Latest.Root, state.Total));
        var document = StepEvidenceCodec.Read(blobs, result.Binding, result.Latest.Artifact);
        Assert.Equal(37, document.ExitCode);
        var reader = new StepEvidenceReader(source.Instance, source.Database, new());
        Assert.Equal(BusinessOutcome.Succeeded, reader.Read(result.Binding, result.Latest.Artifact, true).Business);
        var judgement = Assert.IsType<RunJudgement>(RunJudgementStore.Read(source.Instance, result.Binding));
        Assert.Equal(document.Generation, judgement.Generation);
        Assert.Equal("actual final", judgement.Decision?.Reason);
        Assert.Null(judgement.Diagnostic);
        Assert.Equal(document.Root, Assert.Single(AssertJobsStopped(source, state)).Root);
        Assert.Equal(0, fixture.Consumer.Queue.PendingReconciliationCount);
    }

    [Fact(DisplayName = "An Actually Accepted Script Failure Stops Its Primary And Closes Both Real Native Families")]
    public async Task StopsFailedJudgement()
    {
        using var fixture = new JudgementIntegrationFixture(AutomationJudgementLanguage.JavaScript,
            "function nexusJudge(value) { return {outcome:'failed',reason:'actual script failure'}; }", mode: "wait");
        var receipt = Assert.IsType<AttemptReceipt>(await fixture.Consumer.RunNextAsync(default));
        Assert.Equal(BusinessOutcome.Failed, receipt.Facts.Business); Assert.Equal(EngineOutcome.Unknown, receipt.Facts.Engine);
        Assert.Equal(LifecycleOutcome.Completed, receipt.Facts.Lifecycle);
        var state = fixture.State; var result = Assert.Single(StepResultCodec.Read(state.Latest.Root, state.Total));
        var document = StepEvidenceCodec.Read(new(fixture.Source.Instance, new()), result.Binding, result.Latest.Artifact);
        Assert.Equal("execution_business_failed", document.Stop!.ReasonCode);
        Assert.DoesNotContain(StepResultCodec.ReadAll(state.Latest.Root), item => item.Stage == "observed" && item.Business == BusinessOutcome.Failed);
        AssertJobsStopped(fixture.Source, state);
    }

    [Theory(DisplayName = "Cancellation Stops Both Native Jobs While The Interpreter Is Busy And Publishes No Late Success")]
    [InlineData(AutomationJudgementLanguage.JavaScript)]
    [InlineData(AutomationJudgementLanguage.Python)]
    public async Task CancelsBusyWorkers(AutomationJudgementLanguage language)
    {
        await using var server = new NativeHttpFixture();
        var address = new Uri(server.Address, "interpreter-entered");
        var script = language == AutomationJudgementLanguage.JavaScript ? $$"""
            function nexusJudge(value) {
                nexus.probes.httpGet({url:'{{address}}',timeoutMs:15000});
                while (true) {}
            }
            """ : $$"""
            def nexus_judge(value):
                nexus.probes.httpGet({'url':'{{address}}','timeoutMs':15000})
                return {'outcome':'succeeded','reason':'too late'}
            """;
        using var fixture = new JudgementIntegrationFixture(language, script, mode: "wait");
        var running = fixture.Consumer.RunNextAsync(default);
        AttemptReceipt receipt;
        Dictionary<string, KernelProcessIdentity[]> living;
        try
        {
            await fixture.Ready();
            var pending = await server.PendingRequest.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal("/interpreter-entered", pending.Target);
            var jobs = fixture.State.Jobs;
            Assert.Equal("process", Assert.Single(jobs).Role);
            living = jobs.ToDictionary(job => job.JobName, job =>
            {
                using var handle = JobNative.OpenJobObjectW(4, false, job.JobName);
                Assert.False(handle.IsInvalid);
                var members = JobStateReader.ActiveProcessIds(handle).Select(pid =>
                {
                    using var process = JobNative.OpenProcess(0x1000, false, pid);
                    Assert.False(process.IsInvalid);
                    return ProcessIdentityReader.ReadKernel(process, pid);
                }).ToArray();
                Assert.NotEmpty(members);
                return members;
            });
            Assert.False(server.PeerClosed.IsCompleted);
            fixture.Cancel();
            await server.PeerClosed.WaitAsync(TimeSpan.FromSeconds(5));
            receipt = Assert.IsType<AttemptReceipt>(await running.WaitAsync(TimeSpan.FromSeconds(30)));
        }
        finally
        {
            if (!running.IsCompleted)
            {
                fixture.Cancel(); await running.WaitAsync(TimeSpan.FromSeconds(30));
            }
        }
        Assert.Equal(LifecycleOutcome.Cancelled, receipt.Facts.Lifecycle); Assert.Equal(BusinessOutcome.Unverified, receipt.Facts.Business);
        Assert.Equal(RecoveryOutcome.Restored, receipt.Facts.Recovery);
        var state = fixture.State; var result = Assert.Single(StepResultCodec.Read(state.Latest.Root, state.Total));
        foreach (var closure in AssertJobsStopped(fixture.Source, state))
            Assert.All(living[closure.JobName], member => Assert.Contains(member, closure.Family.Select(KernelProcessIdentity.From)));
        var document = StepEvidenceCodec.Read(new(fixture.Source.Instance, new()), result.Binding, result.Latest.Artifact);
        Assert.Null(document.Stop);
        Assert.Null(RunJudgementStore.Read(fixture.Source.Instance, result.Binding)?.Decision);
        Assert.DoesNotContain(StepResultCodec.ReadAll(state.Latest.Root), item => item.Business == BusinessOutcome.Succeeded);
        Assert.Equal(0, fixture.Consumer.Queue.PendingReconciliationCount);
    }

    [Fact(DisplayName = "Final Decision Rejects A Forged Step Generation")]
    public async Task RejectsForgedGeneration()
    {
        using var fixture = new JudgementIntegrationFixture(AutomationJudgementLanguage.JavaScript,
            "function nexusJudge(value) { return {outcome:value.isFinal?'succeeded':'unverified',reason:'actual final'}; }", configuration: true);
        _ = await fixture.Consumer.RunNextAsync(default);
        var source = fixture.Source;
        var state = fixture.State;
        var result = Assert.Single(StepResultCodec.Read(state.Latest.Root, state.Total));
        var blobs = new RuntimePayloadStore(source.Instance, new());
        var document = StepEvidenceCodec.Read(blobs, result.Binding, result.Latest.Artifact);
        var forged = StepEvidenceCodec.Write(blobs, document with { Generation = document.Generation + 1 });
        var reader = new StepEvidenceReader(source.Instance, source.Database, new());
        Assert.Equal(BusinessOutcome.Succeeded, reader.Read(result.Binding, result.Latest.Artifact, true).Business);
        Assert.Throws<IOException>(() => reader.Read(result.Binding, forged, true));
    }

    private static FrozenJobClosure[] AssertJobsStopped(PlanBuilderFixture source, AttemptWriterState state)
    {
        var store = new JobClosureStore(source.Instance, source.Database, new());
        var values = state.Jobs.Select(job => Assert.IsType<FrozenJobClosure>(store.ReadForExecutionEvidence(state.Journal.JournalId,
            job.WriterId, job.JobName, job.SessionId, null))).ToArray();
        Assert.Single(values);
        foreach (var closure in values)
        {
            Assert.True(closure.WasExecuted);
            Assert.All(closure.Family, member => Assert.Equal(WriterState.Stopped, WriterStopEvidence.ObserveProcess(member)));
        }
        return values;
    }

    private static string FinalScript(AutomationJudgementLanguage language) => language == AutomationJudgementLanguage.JavaScript ?
        "function nexusJudge(value) { console.info('attempt console '+value.generation); nexus.probes.processes({}); return {outcome:value.isFinal?'succeeded':'unverified',reason:'actual final'}; }" :
        "def nexus_judge(value):\n    print('attempt console '+str(value['generation']))\n    nexus.probes.processes({})\n    return {'outcome':'succeeded' if value['isFinal'] else 'unverified','reason':'actual final'}";

}
