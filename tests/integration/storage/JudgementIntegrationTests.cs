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
    [Fact]
    public void DecodesTheExactUtf8TailAcrossGrowthWrapAndSplitCharacters()
    {
        var tail = new JudgementLogTail();
        Assert.Empty(tail.Text());
        var source = new System.Text.StringBuilder();
        foreach (var line in new[] { new string('x', 4095), "开头😀", new string('a', JudgementJson.MaximumLogBytes - 4110),
            "😀", "界", new string('z', JudgementJson.MaximumLogBytes - 7), "尾", "", new string('界', 1400000) })
        {
            source.Append(line).Append('\n');
            tail.AppendLine(line);
            var bytes = JudgementJson.Utf8.GetBytes(source.ToString());
            var first = Math.Max(0, bytes.Length - JudgementJson.MaximumLogBytes);
            while ((bytes[first] & 0xc0) == 0x80) first++;
            Assert.Equal(bytes.Length > JudgementJson.MaximumLogBytes, tail.IsTruncated);
            Assert.Equal(JudgementJson.Utf8.GetString(bytes.AsSpan(first)), tail.Text());
        }
    }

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
